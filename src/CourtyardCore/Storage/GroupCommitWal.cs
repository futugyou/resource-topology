using System.Threading.Channels;

namespace CourtyardCore.Storage;

public sealed record SegmentMeta(
    ulong SegmentId,
    string Path,
    ulong MinSeq,
    ulong MaxSeq);

public sealed record WalEnvelope(
    ulong Sequence,
    WalRecord Record);

public sealed record SegmentInfo(
    ulong Id,
    string FilePath,
    ulong MinSequence,
    ulong MaxSequence);

public sealed class WalAdvancedOptions : WalOptions
{
    public string DirectoryPath { get; init; } = "data/wal";
    public string SegmentPrefix { get; init; } = "wal-";
    public string SegmentExtension { get; init; } = ".wal";

    /// <summary>Rotate when current segment exceeds this size (e.g. 64 MiB).</summary>
    public long MaxSegmentBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>Group commit: max records per fsync batch.</summary>
    public int MaxBatchRecords { get; init; } = 512;

    /// <summary>Group commit: max payload bytes per fsync batch.</summary>
    public int MaxBatchBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>Group commit: max linger time before forcing a flush.</summary>
    public TimeSpan BatchLinger { get; init; } = TimeSpan.FromMilliseconds(2);

    /// <summary>Channel capacity for backpressure under overload.</summary>
    public int QueueCapacity { get; init; } = 8192;
}

public sealed class GroupCommitWal : IAsyncDisposable
{
    private sealed record WriteRequest(
        WalRecord Record,
        TaskCompletionSource<ulong> Completion);

    private readonly WalAdvancedOptions _options;
    private readonly Channel<WriteRequest> _queue;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _writerLoopTask;

    private ulong _nextSequence;
    private ulong _durableSequence;
    private ulong _nextSegmentId = 1;
    private FileWal? _activeSegment; private ulong _activeSegmentMinSeq;
    private ulong _activeSegmentMaxSeq;
    private long _activeSegmentBytes;

    private readonly List<SegmentMeta> _segments = [];
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private GroupCommitWal(WalAdvancedOptions options)
    {
        _options = options;
        _queue = Channel.CreateBounded<WriteRequest>(new BoundedChannelOptions(options.QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
        _writerLoopTask = Task.Run(WriterLoopAsync);
    }

    public ulong DurableSequence => Volatile.Read(ref _durableSequence);

    public static async Task<GroupCommitWal> OpenAsync(
        WalAdvancedOptions options,
        ulong initialSequence = 0,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(options.DirectoryPath);
        var wal = new GroupCommitWal(options)
        {
            _nextSequence = initialSequence,
            _durableSequence = initialSequence
        };
        await wal.RecoverSegmentsAsync(ct).ConfigureAwait(false);
        return wal;
    }

    public async ValueTask<ulong> AppendAndWaitAsync(
        WalRecord record,
        CancellationToken token = default)
    {
        var tcs = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        var req = new WriteRequest(record, tcs);

        await _queue.Writer.WriteAsync(req, token).ConfigureAwait(false);
        return await tcs.Task.WaitAsync(token).ConfigureAwait(false);
    }

    private async Task WriterLoopAsync()
    {
        var batch = new List<WriteRequest>(_options.MaxBatchRecords);
        var ct = _cts.Token;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                batch.Clear();

                // 1. Wait for first record
                WriteRequest first;
                try
                {
                    first = await _queue.Reader.ReadAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                batch.Add(first);
                int batchBytes = first.Record.Payload.Length;

                // 2. Coalesce within MaxBatchRecords / MaxBatchBytes / BatchLinger
                using var lingerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lingerCts.CancelAfter(_options.BatchLinger);

                while (batch.Count < _options.MaxBatchRecords && batchBytes < _options.MaxBatchBytes)
                {
                    if (!_queue.Reader.TryRead(out var next))
                    {
                        try
                        {
                            if (!await _queue.Reader.WaitToReadAsync(lingerCts.Token).ConfigureAwait(false))
                                break;
                            continue;
                        }
                        catch (OperationCanceledException)
                        {
                            break; // Linger window elapsed -> flush now
                        }
                    }

                    batch.Add(next);
                    batchBytes += next.Record.Payload.Length;
                }

                await FlushBatchAsync(batch).ConfigureAwait(false);
            }
        }
        finally
        {
            // Drain any remaining items on graceful shutdown
            batch.Clear();
            while (_queue.Reader.TryRead(out var remaining))
                batch.Add(remaining);

            if (batch.Count > 0)
                await FlushBatchAsync(batch).ConfigureAwait(false);
        }
    }

    private async Task FlushBatchAsync(List<WriteRequest> batch)
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // 每条记录分配严格递增的 Sequence，并记录本批首尾 LSN
            var assignedSeqs = new ulong[batch.Count];

            for (int i = 0; i < batch.Count; i++)
            {
                var req = batch[i];
                int frameEstimate = req.Record.Payload.Length + 21; // 4+8+1+4 + 4

                await EnsureActiveSegmentAsync(frameEstimate, CancellationToken.None).ConfigureAwait(false);
                ulong seq = ++_nextSequence;
                assignedSeqs[i] = seq;

                await _activeSegment!.AppendWithSequenceAsync(seq, req.Record, CancellationToken.None)
                    .ConfigureAwait(false);

                if (_activeSegmentMinSeq == 0)
                    _activeSegmentMinSeq = seq;
                _activeSegmentMaxSeq = seq;
                _activeSegmentBytes += frameEstimate;
            }

            // 整批单次 fsync
            await _activeSegment!.FlushAsync(CancellationToken.None).ConfigureAwait(false);

            ulong batchMaxSeq = assignedSeqs[^1];
            Volatile.Write(ref _durableSequence, batchMaxSeq);

            SyncActiveSegmentMeta();

            // 返回每条记录各自对应的 Sequence（便于调用方做精确水位对齐）
            for (int i = 0; i < batch.Count; i++)
                batch[i].Completion.TrySetResult(assignedSeqs[i]);
        }
        catch (Exception ex)
        {
            foreach (var req in batch)
                req.Completion.TrySetException(ex);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }
    private void SyncActiveSegmentMeta()
    {
        if (_activeSegment is null || _segments.Count == 0)
            return;

        int last = _segments.Count - 1;
        var cur = _segments[last];
        _segments[last] = cur with
        {
            MinSeq = _activeSegmentMinSeq == 0 ? cur.MinSeq : _activeSegmentMinSeq,
            MaxSeq = Math.Max(cur.MaxSeq, _activeSegmentMaxSeq)
        };
    }

    private async Task EnsureActiveSegmentAsync(int incomingBytes, CancellationToken ct)
    {
        if (_activeSegment is not null && _activeSegmentBytes + incomingBytes <= _options.MaxSegmentBytes)
            return;

        await RotateCoreAsync(ct).ConfigureAwait(false);
    }

    public async Task RotateAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RotateCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task RotateCoreAsync(CancellationToken ct)
    {
        if (_activeSegment is not null)
        {
            await _activeSegment.FlushAsync(ct).ConfigureAwait(false);
            SyncActiveSegmentMeta();
            await _activeSegment.DisposeAsync().ConfigureAwait(false);
            _activeSegment = null;
        }

        ulong segId = _nextSegmentId++;
        string fileName = $"{_options.SegmentPrefix}{segId:D6}{_options.SegmentExtension}";
        string path = Path.Combine(_options.DirectoryPath, fileName);

        _activeSegment = await FileWal.OpenAsync(
                path,
                _options,
                initialSequence: _nextSequence,
                token: ct)
            .ConfigureAwait(false);

        _activeSegmentBytes = new FileInfo(path).Length;
        _activeSegmentMinSeq = 0;
        _activeSegmentMaxSeq = _nextSequence;

        _segments.Add(new SegmentMeta(segId, path, MinSeq: 0, MaxSeq: _nextSequence));
    }

    /// <summary>
    /// Call after a MemTable flush / snapshot has durably persisted all records
    /// with Sequence <= checkpointSequence.
    /// </summary>
    public async Task CheckpointAsync(ulong checkpointSequence, CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Keep at least the active segment (index ^ 1)
            for (int i = _segments.Count - 2; i >= 0; i--)
            {
                var seg = _segments[i];
                if (seg.MaxSeq > 0 && seg.MaxSeq <= checkpointSequence)
                {
                    if (File.Exists(seg.Path))
                        File.Delete(seg.Path);
                    _segments.RemoveAt(i);
                }
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task RecoverSegmentsAsync(CancellationToken ct)
    {
        var files = Directory.GetFiles(
                _options.DirectoryPath,
                $"{_options.SegmentPrefix}*{_options.SegmentExtension}")
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();

        if (files.Length == 0)
        {
            await RotateCoreAsync(ct).ConfigureAwait(false);
            return;
        }

        foreach (var path in files)
        {
            ulong segId = ParseSegmentId(path);
            ulong minSeq = 0;
            ulong maxSeq = 0;

            await using (var seg = await FileWal.OpenAsync(
                path,
                _options,
                initialSequence: 0,
                token: ct).ConfigureAwait(false))
            {
                await seg.ReplayAsync(entry =>
                {
                    if (minSeq == 0) minSeq = entry.Sequence;
                    maxSeq = entry.Sequence;
                    if (entry.Sequence > _nextSequence)
                        _nextSequence = entry.Sequence;
                    return ValueTask.CompletedTask;
                }, ct).ConfigureAwait(false);
            }

            _segments.Add(new SegmentMeta(segId, path, minSeq, maxSeq));
            _nextSegmentId = Math.Max(_nextSegmentId, segId + 1);
        }

        Volatile.Write(ref _durableSequence, _nextSequence);

        // Re-open the last segment as the active writer
        var last = _segments[^1];
        _activeSegment = await FileWal.OpenAsync(
                last.Path,
                _options,
                initialSequence: _nextSequence,
                token: ct)
            .ConfigureAwait(false);

        _activeSegmentBytes = new FileInfo(last.Path).Length;
        _activeSegmentMinSeq = last.MinSeq;
        _activeSegmentMaxSeq = Math.Max(last.MaxSeq, _nextSequence);
    }

    private ulong ParseSegmentId(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var span = name.AsSpan(_options.SegmentPrefix.Length);
        return ulong.TryParse(span, out var id) ? id : 0;
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _cts.CancelAsync().ConfigureAwait(false);
        await _writerLoopTask.ConfigureAwait(false);

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_activeSegment is not null)
            {
                await _activeSegment.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                await _activeSegment.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _lifecycleLock.Release();
            _lifecycleLock.Dispose();
            _cts.Dispose();
        }
    }
}