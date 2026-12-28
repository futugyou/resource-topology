namespace CourtyardCore.Storage;

using System.IO.Hashing;
using System.Buffers.Binary;
using System.Formats.Cbor;
public enum WalOperation : byte
{
    Put = 0x01,
    Delete = 0x02,
    Batch = 0x03
}

public sealed record WalRecord(
    WalOperation Op,
    ReadOnlyMemory<byte> Payload);

public sealed record WalEntry(
    ulong Sequence,
    WalOperation Op,
    ReadOnlyMemory<byte> Payload);

public interface IWAL : IAsyncDisposable
{
    ValueTask<ulong> AppendAsync(WalRecord record, CancellationToken token = default);

    ValueTask ReplayAsync(Func<WalEntry, ValueTask> handler, CancellationToken token = default);

    ValueTask FlushAsync(CancellationToken token = default);
}

public sealed class WalOptions
{
    public const ushort CurrentVersion = 1;
    public const uint DefaultMaxRecordLength = 16 * 1024 * 1024; // 16 MiB

    public uint MaxRecordLength { get; init; } = DefaultMaxRecordLength;
    public int WriteBufferSize { get; init; } = 64 * 1024;
    /// <summary>是否在每次 Append 后立即 Flush（false 时由 FlushAsync 批量 Sync）。</summary>
    public bool AutoFlush { get; init; } = false;
    /// <summary>
    /// Whether to automatically truncate an incomplete or corrupted WAL tail.
    /// Middle-of-file corruption always throws.
    /// </summary>
    public bool TruncateOnCorruption { get; init; } = true;
}

public sealed record PutPayload(string Key, ReadOnlyMemory<byte> ValueCbor);
public sealed record DeletePayload(string Key);
public sealed record BatchPayload(
    IReadOnlyList<string> Deletes,
    IReadOnlyDictionary<string, ReadOnlyMemory<byte>> Puts);

public static class WalPayloadCodec
{
    public static byte[] EncodePut(string key, ReadOnlyMemory<byte> valueCbor)
    {
        var writer = new CborWriter();
        writer.WriteStartMap(2);
        writer.WriteTextString("key");
        writer.WriteTextString(key);
        writer.WriteTextString("value");
        writer.WriteEncodedValue(valueCbor.Span);
        writer.WriteEndMap();
        return writer.Encode();
    }

    public static byte[] EncodeDelete(string key)
    {
        var writer = new CborWriter();
        writer.WriteStartMap(1);
        writer.WriteTextString("key");
        writer.WriteTextString(key);
        writer.WriteEndMap();
        return writer.Encode();
    }

    public static byte[] EncodeBatch(
        IReadOnlyList<string> deletes,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> puts)
    {
        var writer = new CborWriter();
        writer.WriteStartMap(2);

        writer.WriteTextString("deletes");
        writer.WriteStartArray(deletes.Count);
        foreach (var d in deletes)
            writer.WriteTextString(d);
        writer.WriteEndArray();

        writer.WriteTextString("puts");
        writer.WriteStartMap(puts.Count);
        foreach (var (k, v) in puts)
        {
            writer.WriteTextString(k);
            writer.WriteEncodedValue(v.Span);
        }
        writer.WriteEndMap();

        writer.WriteEndMap();
        return writer.Encode();
    }

    public static PutPayload DecodePut(ReadOnlyMemory<byte> payload)
    {
        var reader = new CborReader(payload, CborConformanceMode.Strict);
        string? key = null;
        ReadOnlyMemory<byte> valueCbor = ReadOnlyMemory<byte>.Empty;

        reader.ReadStartMap();
        while (reader.PeekState() != CborReaderState.EndMap)
        {
            var field = reader.ReadTextString();
            if (field == "key")
                key = reader.ReadTextString();
            else if (field == "value")
                valueCbor = reader.ReadEncodedValue();
            else
                reader.SkipValue();
        }
        reader.ReadEndMap();
        if (reader.BytesRemaining != 0)
            throw new InvalidDataException("Trailing data in CBOR payload.");
        return new PutPayload(key ?? throw new InvalidDataException("Missing 'key'"), valueCbor);
    }

    public static DeletePayload DecodeDelete(ReadOnlyMemory<byte> payload)
    {
        var reader = new CborReader(payload, CborConformanceMode.Strict);
        string? key = null;

        reader.ReadStartMap();
        while (reader.PeekState() != CborReaderState.EndMap)
        {
            var field = reader.ReadTextString();
            if (field == "key")
                key = reader.ReadTextString();
            else
                reader.SkipValue();
        }
        reader.ReadEndMap();
        if (reader.BytesRemaining != 0)
            throw new InvalidDataException("Trailing data in CBOR payload.");
        return new DeletePayload(key ?? throw new InvalidDataException("Missing 'key'"));
    }

    public static BatchPayload DecodeBatch(ReadOnlyMemory<byte> payload)
    {
        var reader = new CborReader(payload, CborConformanceMode.Strict);
        var deletes = new List<string>();
        var puts = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);

        reader.ReadStartMap();
        while (reader.PeekState() != CborReaderState.EndMap)
        {
            var field = reader.ReadTextString();
            if (field == "deletes")
            {
                reader.ReadStartArray();
                while (reader.PeekState() != CborReaderState.EndArray)
                    deletes.Add(reader.ReadTextString());
                reader.ReadEndArray();
            }
            else if (field == "puts")
            {
                reader.ReadStartMap();
                while (reader.PeekState() != CborReaderState.EndMap)
                {
                    var k = reader.ReadTextString();
                    var v = reader.ReadEncodedValue();
                    puts[k] = v;
                }
                reader.ReadEndMap();
            }
            else
            {
                reader.SkipValue();
            }
        }
        reader.ReadEndMap();
        if (reader.BytesRemaining != 0)
            throw new InvalidDataException("Trailing data in CBOR payload.");
        return new BatchPayload(deletes, puts);
    }
}

public sealed class FileWal : IWAL
{
    private static readonly byte[] RecordMagic = "WAL1"u8.ToArray(); // 4 bytes
    private static readonly byte[] FileMagic = "WALH"u8.ToArray(); // 4 bytes
    private const int HeaderSize = 8;                  // Magic(4) + Version(2) + Flags(2)
    private const int FrameHeaderSize = 4 + 8 + 1 + 4; // Magic(4) + Sequence(8) + Op(1) + Length(4)
    private const int CrcSize = 4;

    private readonly string _filePath;
    private readonly WalOptions _options;
    private readonly FileStream _stream;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _replayGate = new(1, 1);
    private bool _isReplaying;
    private bool _disposed;
    private ulong _lastSequence;
    public ulong LastSequence => _lastSequence;

    private FileWal(string filePath, WalOptions options, FileStream stream)
    {
        _filePath = filePath;
        _options = options;
        _stream = stream;
    }

    public static async Task<FileWal> OpenAsync(
        string filePath,
        WalOptions? options = null,
        ulong initialSequence = 0,
        CancellationToken token = default)
    {
        options ??= new WalOptions();
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var stream = new FileStream(
            filePath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.Read,
            bufferSize: options.WriteBufferSize,
            useAsync: true);

        try
        {
            var wal = new FileWal(filePath, options, stream) { _lastSequence = initialSequence };
            await wal.InitializeHeaderAsync(token).ConfigureAwait(false);
            return wal;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static void ValidateOperation(WalOperation op)
    {
        if (op is not (
            WalOperation.Put or
            WalOperation.Delete or
            WalOperation.Batch))
        {
            throw new ArgumentOutOfRangeException(
                nameof(op), op, "Unknown WAL operation.");
        }
    }

    private async Task InitializeHeaderAsync(CancellationToken ct)
    {
        if (_stream.Length == 0)
        {
            Span<byte> header = stackalloc byte[HeaderSize];
            FileMagic.CopyTo(header);
            BinaryPrimitives.WriteUInt16BigEndian(header[4..6], WalOptions.CurrentVersion);
            BinaryPrimitives.WriteUInt16BigEndian(header[6..8], 0); // Flags

            _stream.Position = 0;
            await _stream.WriteAsync(header.ToArray(), ct).ConfigureAwait(false);
            await FlushCoreAsync(ct).ConfigureAwait(false);
            return;
        }

        if (_stream.Length < HeaderSize)
            throw new InvalidDataException("WAL file header is truncated.");

        var buf = new byte[HeaderSize];
        _stream.Position = 0;
        await ReadExactAsync(buf, ct).ConfigureAwait(false);

        if (!buf.AsSpan(0, 4).SequenceEqual(FileMagic))
            throw new InvalidDataException("Invalid WAL file magic header.");

        ushort version = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(4, 2));
        if (version != WalOptions.CurrentVersion)
            throw new NotSupportedException($"Unsupported WAL version: {version}");

        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(6, 2));
        if (flags != 0)
            throw new NotSupportedException($"Unsupported WAL flags: {flags}");
    }

    public ValueTask<ulong> AppendAsync(WalRecord record, CancellationToken cancellationToken = default)
            => AppendInternalAsync(explicitSequence: null, record, cancellationToken);

    public ValueTask AppendWithSequenceAsync(
      ulong sequence,
      WalRecord record,
      CancellationToken cancellationToken = default)
    {
        if (sequence == 0)
            throw new ArgumentOutOfRangeException(nameof(sequence), "Sequence must be >= 1.");
        return AppendInternalAsync(sequence, record, cancellationToken).AsTask() is { } t
            ? new ValueTask(t)
            : ValueTask.CompletedTask;
    }

    public async ValueTask<ulong> AppendInternalAsync(ulong? explicitSequence, WalRecord record, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ThrowIfDisposed();

        ValidateOperation(record.Op);

        if (record.Payload.Length > _options.MaxRecordLength)
            throw new InvalidDataException($"WAL record payload ({record.Payload.Length} bytes) exceeds max ({_options.MaxRecordLength} bytes).");

        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ulong seq;
            if (explicitSequence.HasValue)
            {
                seq = explicitSequence.Value;
                if (seq <= _lastSequence)
                    throw new InvalidOperationException(
                        $"Non-monotonic sequence {seq} <= last {_lastSequence}.");
            }
            else
            {
                seq = _lastSequence + 1;
            }

            uint length = (uint)record.Payload.Length;
            int bodySize = FrameHeaderSize + record.Payload.Length;
            byte[] frame = new byte[bodySize + CrcSize];

            // [Magic:4][Sequence:8][Op:1][Length:4]
            RecordMagic.CopyTo(frame.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(4, 8), seq);
            frame[12] = (byte)record.Op;
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(13, 4), length);

            // [Payload:N]
            record.Payload.Span.CopyTo(frame.AsSpan(FrameHeaderSize, record.Payload.Length));

            // [CRC32C:4] over Magic + Sequence + Op + Length + Payload
            var crc = new Crc32(Crc32ParameterSet.Crc32C);
            crc.Append(frame.AsSpan(0, bodySize));
            uint checksum = crc.GetCurrentHashAsUInt32();
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(bodySize, 4), checksum);

            _stream.Position = _stream.Length;
            await _stream.WriteAsync(frame, token).ConfigureAwait(false);
            _lastSequence = seq;

            if (_options.AutoFlush)
                await FlushCoreAsync(token).ConfigureAwait(false);

            return seq;
        }
        finally
        {
            _gate.Release();
        }
    }

    // 获取 replayGate
    //     |
    // 获取 gate
    //     |
    // 设置 _isReplaying = true
    // 记录当前文件长度
    // 释放 gate
    //     |
    // 循环读取一条完整记录
    //     |
    // 获取 gate -> 读取 -> 释放 gate
    //     |
    // 调用 handler（不持有 gate）
    //     |
    // 下一条记录
    //     |
    // Replay 完成
    //     |
    // 获取 gate
    // 设置 _isReplaying = false
    // 释放 gate
    //     |
    // 释放 replayGate
    public async ValueTask ReplayAsync(Func<WalEntry, ValueTask> handler, CancellationToken token = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(handler);

        await _replayGate.WaitAsync(token).ConfigureAwait(false);

        try
        {
            long replayLength;

            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();

                _isReplaying = true;
                replayLength = _stream.Length;
            }
            finally
            {
                _gate.Release();
            }

            try
            {
                long offset = HeaderSize;

                while (offset < replayLength)
                {
                    WalEntry? record = null;

                    await _gate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        ThrowIfDisposed();

                        _stream.Position = offset;

                        byte[] headerBuf = new byte[FrameHeaderSize];
                        int headerRead = await ReadAtMostAsync(headerBuf, token).ConfigureAwait(false);

                        // 不完整的 Frame Header，属于尾部截断。
                        if (headerRead < FrameHeaderSize)
                        {
                            await HandleTailCorruptionAsync(offset, "Truncated frame header.", token).ConfigureAwait(false);
                            break;
                        }

                        // Magic 错误无法安全确定后续记录边界。
                        if (!headerBuf.AsSpan(0, 4).SequenceEqual(RecordMagic))
                        {
                            throw new InvalidDataException($"Invalid WAL frame magic at offset {offset}.");
                        }

                        ulong seq = BinaryPrimitives.ReadUInt64BigEndian(headerBuf.AsSpan(4, 8)); 
                        if (seq == 0 || (_lastSequence != 0 && seq <= _lastSequence))
                        {
                            await HandleTailCorruptionAsync(offset, $"Invalid sequence {seq} (last {_lastSequence}).", token).ConfigureAwait(false);
                            break;
                        }
 
                        var op = (WalOperation)headerBuf[12];
                        if (op is not (
                            WalOperation.Put or
                            WalOperation.Delete or
                            WalOperation.Batch))
                        {
                            throw new InvalidDataException($"Unknown WAL op: 0x{(byte)op:X2} at offset {offset}.");
                        }

                        uint length = BinaryPrimitives.ReadUInt32BigEndian(headerBuf.AsSpan(13, 4));

                        if (length > _options.MaxRecordLength)
                        {
                            throw new InvalidDataException($"Record length {length} exceeds max at offset {offset}.");
                        }

                        long recordEnd = offset + FrameHeaderSize + length + CrcSize;

                        // Payload 或 CRC 不完整，只能发生在文件尾部。
                        if (recordEnd > replayLength)
                        {
                            await HandleTailCorruptionAsync(offset, "Truncated payload or CRC at EOF.", token).ConfigureAwait(false);
                            break;
                        }

                        int payloadLength = checked((int)length);
                        byte[] payloadAndCrc = new byte[payloadLength + CrcSize];

                        await ReadExactAsync(payloadAndCrc, token).ConfigureAwait(false);

                        var payloadSpan = payloadAndCrc.AsSpan(0, payloadLength);

                        uint expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(payloadAndCrc.AsSpan(payloadLength, CrcSize));

                        var crc = new Crc32(Crc32ParameterSet.Crc32C);
                        crc.Append(headerBuf);
                        crc.Append(payloadSpan);

                        uint actualCrc = crc.GetCurrentHashAsUInt32();

                        if (actualCrc != expectedCrc)
                        {
                            if (recordEnd != replayLength)
                            {
                                throw new InvalidDataException(
                                    $"CRC32C mismatch in middle of WAL at offset {offset}.");
                            }

                            await HandleTailCorruptionAsync(
                                offset,
                                "CRC32C mismatch at WAL tail.",
                                token).ConfigureAwait(false);
                            break;
                        }

                        record = new WalEntry(
                            seq,
                            op,
                            payloadAndCrc.AsMemory(0, payloadLength));

                        offset = recordEnd;
                    }
                    finally
                    {
                        _gate.Release();
                    }

                    // 重点：不持有 _gate 调用外部代码。
                    await handler(record!).ConfigureAwait(false);
                }
            }
            finally
            {
                await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    _isReplaying = false;
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
        finally
        {
            _replayGate.Release();
        }
    }

    public async ValueTask FlushAsync(CancellationToken token = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await FlushCoreAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask FlushCoreAsync(CancellationToken ct)
    {
        await _stream.FlushAsync(ct).ConfigureAwait(false);
        _stream.Flush(flushToDisk: true); // fsync / FlushFileBuffers
    }

    private async Task HandleTailCorruptionAsync(long validOffset, string reason, CancellationToken ct)
    {
        if (!_options.TruncateOnCorruption)
        {
            throw new InvalidDataException($"WAL corruption at offset {validOffset}: {reason}");
        }

        _stream.SetLength(validOffset);
        await FlushCoreAsync(ct).ConfigureAwait(false);
    }

    private async Task ReadExactAsync(byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await _stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException("Unexpected EOF while reading WAL.");
            total += n;
        }
    }

    private async Task<int> ReadAtMostAsync(byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await _stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (n == 0)
                break;
            total += n;
        }
        return total;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public async ValueTask DisposeAsync()
    {
        await _replayGate.WaitAsync().ConfigureAwait(false);

        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed)
                    return;

                _disposed = true;

                await FlushCoreAsync(CancellationToken.None).ConfigureAwait(false);

                await _stream.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            _replayGate.Release();
        }
    }
}