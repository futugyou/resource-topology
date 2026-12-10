using System.Diagnostics.CodeAnalysis;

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

[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)]
public interface IStorageBackend<TKey, TValue> where TKey : notnull
{
    ValueTask PutAsync(TKey key, TValue value, CancellationToken token = default);
    ValueTask PutAllAsync(IDictionary<TKey, TValue> entries, CancellationToken token = default);
    ValueTask PutAllAtomicallyAsync(IDictionary<TKey, TValue> entries, CancellationToken token = default);

    ValueTask<TValue?> GetAsync(TKey key, CancellationToken token = default);
    ValueTask DeleteAsync(TKey key, CancellationToken token = default);
    ValueTask DeleteAllAtomicallyAsync(IEnumerable<TKey> keys, CancellationToken token = default);
    ValueTask ApplyAsync(StorageBatch<TKey, TValue> batch, CancellationToken token = default);

    ValueTask<IList<TValue>> ScanAsync(Func<TKey, bool> keyFilter, CancellationToken token = default);
    ValueTask<ISet<TKey>> KeysAsync(CancellationToken token = default);
    ValueTask<bool> IsEmptyAsync(CancellationToken token = default);

    ValueTask CheckpointAsync(CancellationToken token = default);
    ValueTask FlushAsync(CancellationToken token = default);
    ValueTask LoadAsync(CancellationToken token = default);
    ValueTask ClearAsync(CancellationToken token = default);
}

public abstract class StorageBackendBase<TKey, TValue> : IStorageBackend<TKey, TValue>
    where TKey : notnull
{
    public abstract ValueTask PutAsync(TKey key, TValue value, CancellationToken token = default);
    public abstract ValueTask<TValue?> GetAsync(TKey key, CancellationToken token = default);
    public abstract ValueTask DeleteAsync(TKey key, CancellationToken token = default);
    public abstract ValueTask<IList<TValue>> ScanAsync(Func<TKey, bool> keyFilter, CancellationToken token = default);
    public abstract ValueTask<ISet<TKey>> KeysAsync(CancellationToken token = default);
    public abstract ValueTask FlushAsync(CancellationToken token = default);
    public abstract ValueTask LoadAsync(CancellationToken token = default);
    public abstract ValueTask ClearAsync(CancellationToken token = default);

    public virtual async ValueTask PutAllAsync(IDictionary<TKey, TValue> entries, CancellationToken token = default)
    {
        foreach (var pair in entries)
        {
            token.ThrowIfCancellationRequested();
            await PutAsync(pair.Key, pair.Value, token).ConfigureAwait(false);
        }
    }

    public virtual ValueTask PutAllAtomicallyAsync(IDictionary<TKey, TValue> entries, CancellationToken token = default)
    {
        return ApplyAsync(StorageBatch<TKey, TValue>.FromPuts(entries), token);
    }

    public virtual ValueTask DeleteAllAtomicallyAsync(IEnumerable<TKey> keys, CancellationToken token = default)
    {
        return ApplyAsync(StorageBatch<TKey, TValue>.FromDeletes(keys), token);
    }

    public virtual ValueTask ApplyAsync(StorageBatch<TKey, TValue> batch, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();

        var isPureDeletes = batch.Puts.Count == 0 && batch.Deletes.Count > 0;
        var message = isPureDeletes
            ? "Atomic deletions are not supported by this backend"
            : "Atomic batches are not supported by this backend";

        return ValueTask.FromException(new NotSupportedException(message));
    }

    public virtual async ValueTask<bool> IsEmptyAsync(CancellationToken token = default)
    {
        var keys = await KeysAsync(token).ConfigureAwait(false);
        return keys.Count == 0;
    }

    public virtual ValueTask CheckpointAsync(CancellationToken token = default)
    {
        return FlushAsync(token);
    }
}