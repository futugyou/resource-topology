namespace CourtyardCore.Storage;

public record StorageBatch<K, V>(IDictionary<K, V> Puts, HashSet<K> Deletes) where K : notnull
{
    public static StorageBatch<K, V> Of(IDictionary<K, V> puts, IEnumerable<K> deletes)
    {
        var hs = deletes.ToHashSet();
        return new StorageBatch<K, V>(puts, hs);
    }

    public static StorageBatch<K, V> FromPuts(IDictionary<K, V> puts)
    {
        return new StorageBatch<K, V>(puts, []);
    }

    public static StorageBatch<K, V> FromDeletes(IEnumerable<K> deletes)
    {
        return Of(new Dictionary<K, V>(), deletes);
    }

    public bool IsEmpty()
    {
        return Puts.Count == 0 && Deletes.Count == 0;
    }
}

public interface IStorageBackend<TKey, TValue> where TKey : notnull
{
    ValueTask PutAsync(TKey key, TValue value, CancellationToken cancellationToken = default);
    ValueTask PutAllAsync(IDictionary<TKey, TValue> entries, CancellationToken cancellationToken = default);
    ValueTask PutAllAtomicallyAsync(IDictionary<TKey, TValue> entries, CancellationToken cancellationToken = default);

    ValueTask<TValue?> GetAsync(TKey key, CancellationToken cancellationToken = default);
    ValueTask DeleteAsync(TKey key, CancellationToken cancellationToken = default);
    ValueTask DeleteAllAtomicallyAsync(IEnumerable<TKey> keys, CancellationToken cancellationToken = default);
    ValueTask ApplyAsync(StorageBatch<TKey, TValue> batch, CancellationToken cancellationToken = default);

    ValueTask<IList<TValue>> ScanAsync(Func<TKey, bool> keyFilter, CancellationToken cancellationToken = default);
    ValueTask<ISet<TKey>> KeysAsync(CancellationToken cancellationToken = default);
    ValueTask<bool> IsEmptyAsync(CancellationToken cancellationToken = default);

    ValueTask CheckpointAsync(CancellationToken cancellationToken = default);
    ValueTask FlushAsync(CancellationToken cancellationToken = default);
    ValueTask LoadAsync(CancellationToken cancellationToken = default);
    ValueTask ClearAsync(CancellationToken cancellationToken = default);
}

public abstract class StorageBackendBase<TKey, TValue> : IStorageBackend<TKey, TValue>
    where TKey : notnull
{
    public abstract ValueTask PutAsync(TKey key, TValue value, CancellationToken cancellationToken = default);
    public abstract ValueTask<TValue?> GetAsync(TKey key, CancellationToken cancellationToken = default);
    public abstract ValueTask DeleteAsync(TKey key, CancellationToken cancellationToken = default);
    public abstract ValueTask<IList<TValue>> ScanAsync(Func<TKey, bool> keyFilter, CancellationToken cancellationToken = default);
    public abstract ValueTask<ISet<TKey>> KeysAsync(CancellationToken cancellationToken = default);
    public abstract ValueTask FlushAsync(CancellationToken cancellationToken = default);
    public abstract ValueTask LoadAsync(CancellationToken cancellationToken = default);
    public abstract ValueTask ClearAsync(CancellationToken cancellationToken = default);

    public virtual async ValueTask PutAllAsync(
        IDictionary<TKey, TValue> entries,
        CancellationToken cancellationToken = default)
    {
        foreach (var pair in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await PutAsync(pair.Key, pair.Value, cancellationToken).ConfigureAwait(false);
        }
    }

    public virtual ValueTask PutAllAtomicallyAsync(
        IDictionary<TKey, TValue> entries,
        CancellationToken cancellationToken = default)
    {
        return ApplyAsync(StorageBatch<TKey, TValue>.FromPuts(entries), cancellationToken);
    }

    public virtual ValueTask DeleteAllAtomicallyAsync(
        IEnumerable<TKey> keys,
        CancellationToken cancellationToken = default)
    {
        return ApplyAsync(StorageBatch<TKey, TValue>.FromDeletes(keys), cancellationToken);
    }

    public virtual ValueTask ApplyAsync(
        StorageBatch<TKey, TValue> batch,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var isPureDeletes = batch.Puts.Count == 0 && batch.Deletes.Count > 0;
        var message = isPureDeletes
            ? "Atomic deletions are not supported by this backend"
            : "Atomic batches are not supported by this backend";

        return ValueTask.FromException(new NotSupportedException(message));
    }

    public virtual async ValueTask<bool> IsEmptyAsync(CancellationToken cancellationToken = default)
    {
        var keys = await KeysAsync(cancellationToken).ConfigureAwait(false);
        return keys.Count == 0;
    }

    public virtual ValueTask CheckpointAsync(CancellationToken cancellationToken = default)
    {
        return FlushAsync(cancellationToken);
    }
}