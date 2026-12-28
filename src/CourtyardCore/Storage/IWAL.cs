namespace CourtyardCore.Storage;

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

public class WalOptions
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
