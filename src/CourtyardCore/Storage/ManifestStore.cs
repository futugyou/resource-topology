
using System.Security.Cryptography;
using System.Text.Json;

namespace CourtyardCore.Storage;

public sealed record ManifestState(
    int Version,
    ulong SnapshotSequence,
    string? SnapshotFile,
    long UpdatedAtUtcTicks,
    string Sha256Hex);

public sealed class ManifestStore
{
    private readonly string _manifestPath;
    private readonly string _tempPath;
    private readonly string _backupPath;

    public ManifestStore(string directoryPath)
    {
        Directory.CreateDirectory(directoryPath);
        _manifestPath = Path.Combine(directoryPath, "MANIFEST");
        _tempPath = Path.Combine(directoryPath, "MANIFEST.tmp");
        _backupPath = Path.Combine(directoryPath, "MANIFEST.bak");
    }

    public async Task<ManifestState?> LoadAsync(CancellationToken ct = default)
    {
        if (File.Exists(_manifestPath))
        {
            var state = await TryReadVerifiedAsync(_manifestPath, ct).ConfigureAwait(false);
            if (state is not null)
                return state;
        }

        // Fallback if primary MANIFEST was lost mid-replacement
        if (File.Exists(_backupPath))
            return await TryReadVerifiedAsync(_backupPath, ct).ConfigureAwait(false);

        return null;
    }

    public async Task SaveAsync(
        ulong snapshotSequence,
        string? snapshotFile,
        CancellationToken ct = default)
    {
        var unsigned = new
        {
            Version = 1,
            SnapshotSequence = snapshotSequence,
            SnapshotFile = snapshotFile,
            UpdatedAtUtcTicks = DateTime.UtcNow.Ticks
        };

        byte[] canonicalBytes = JsonSerializer.SerializeToUtf8Bytes(unsigned);
        string hashHex = Convert.ToHexString(SHA256.HashData(canonicalBytes));

        var state = new ManifestState(
            Version: 1,
            SnapshotSequence: snapshotSequence,
            SnapshotFile: snapshotFile,
            UpdatedAtUtcTicks: unsigned.UpdatedAtUtcTicks,
            Sha256Hex: hashHex);

        byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(
            state,
            new JsonSerializerOptions { WriteIndented = true });

        // 1. Write & fsync temp file
        await using (var fs = new FileStream(
            _tempPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            useAsync: true))
        {
            await fs.WriteAsync(encoded, ct).ConfigureAwait(false);
            await fs.FlushAsync(ct).ConfigureAwait(false);
            fs.Flush(flushToDisk: true);
        }

        // 2. Atomic replace (keep .bak for extra crash resilience)
        if (File.Exists(_manifestPath))
        {
            File.Replace(
                sourceFileName: _tempPath,
                destinationFileName: _manifestPath,
                destinationBackupFileName: _backupPath,
                ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(_tempPath, _manifestPath, overwrite: true);
        }

        // // 3. Best-effort flush of replaced target handle
        // await using var target = new FileStream(
        //     _manifestPath,
        //     FileMode.Open,
        //     FileAccess.Read,
        //     FileShare.ReadWrite,
        //     bufferSize: 1,
        //     useAsync: false);
        // target.Flush(flushToDisk: true);
    }

    private static async Task<ManifestState?> TryReadVerifiedAsync(string path, CancellationToken ct)
    {
        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            var state = JsonSerializer.Deserialize<ManifestState>(bytes);
            if (state is null || state.Version != 1)
                return null;

            var unsigned = new
            {
                state.Version,
                state.SnapshotSequence,
                state.SnapshotFile,
                state.UpdatedAtUtcTicks
            };
            string expectedHash = Convert.ToHexString(
                SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(unsigned)));

            return string.Equals(state.Sha256Hex, expectedHash, StringComparison.OrdinalIgnoreCase)
                ? state
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public sealed record RecoveryReport(
    ulong SnapshotSequence,
    ulong FinalSequence,
    long ReplayedEntries,
    long SkippedEntries);

public sealed class WalRecoveryCoordinator
{
    private readonly ManifestStore _manifest;
    private readonly WalOptions _options;

    public WalRecoveryCoordinator(ManifestStore manifest, WalOptions? options = null)
    {
        _manifest = manifest;
        _options = options ?? new WalOptions();
    }

    public async Task<RecoveryReport> RecoverAsync(
        string walDirectory,
        string segmentPrefix,
        string segmentExtension,
        Func<ulong, CancellationToken, ValueTask> loadSnapshotAsync,
        Func<WalEntry, ValueTask> applyEntryAsync,
        CancellationToken ct = default)
    {
        var manifest = await _manifest.LoadAsync(ct).ConfigureAwait(false);
        ulong snapshotSeq = manifest?.SnapshotSequence ?? 0;

        // Step 1: Restore base state from snapshot
        await loadSnapshotAsync(snapshotSeq, ct).ConfigureAwait(false);

        ulong lastAppliedSeq = snapshotSeq;
        long replayed = 0;
        long skipped = 0;

        // Step 2: Replay segments in ascending ID order
        var segmentPaths = Directory.GetFiles(walDirectory, $"{segmentPrefix}*{segmentExtension}")
            .Select(p => (Path: p, Id: TryParseSegmentId(p, segmentPrefix)))
            .OrderBy(x => x.Id)
            .Select(x => x.Path)
            .ToArray();

        foreach (var path in segmentPaths)
        {
            await using var seg = await FileWal.OpenAsync(
                path,
                _options,
                initialSequence: 0,
                token: ct).ConfigureAwait(false);

            await seg.ReplayAsync(async entry =>
            {
                // Deduplicate against snapshot watermark and already-replayed entries
                if (entry.Sequence <= lastAppliedSeq)
                {
                    skipped++;
                    return;
                }

                await applyEntryAsync(entry).ConfigureAwait(false);
                lastAppliedSeq = entry.Sequence;
                replayed++;
            }, ct).ConfigureAwait(false);
        }

        return new RecoveryReport(snapshotSeq, lastAppliedSeq, replayed, skipped);
    }

    private static ulong TryParseSegmentId(string path, string prefix)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (!name.StartsWith(prefix, StringComparison.Ordinal))
            return 0;
        return ulong.TryParse(name.AsSpan(prefix.Length), out var id) ? id : 0;
    }
}