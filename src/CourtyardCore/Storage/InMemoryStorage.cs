using System.Collections.Concurrent;

namespace CourtyardCore.Storage;

public class InMemoryStorage<K, V> : StorageBackendBase<K, V>, IStorageBackend<K, V> where K : notnull
{
    private volatile ConcurrentDictionary<K, V> _store = new();
    private readonly Lock _writeLock = new();

    public override ValueTask ApplyAsync(StorageBatch<K, V> batch, CancellationToken token = default)
    {
        if (batch.IsEmpty())
        {
            return ValueTask.CompletedTask;
        }

        lock (_writeLock)
        {
            var candidate = new ConcurrentDictionary<K, V>(_store);
            foreach (var key in batch.Deletes)
            {
                candidate.TryRemove(key, out _);
            }
            foreach (var kv in batch.Puts)
            {
                candidate[kv.Key] = kv.Value;
            }
            _store = candidate;
        }

        return ValueTask.CompletedTask;
    }

    public override ValueTask ClearAsync(CancellationToken token = default)
    {
        _store.Clear();
        return ValueTask.CompletedTask;
    }

    public override ValueTask DeleteAsync(K key, CancellationToken token = default)
    {
        _store.Remove(key, out _);
        return ValueTask.CompletedTask;
    }

    public override ValueTask FlushAsync(CancellationToken token = default)
    {
        return ValueTask.CompletedTask;
    }

    public override ValueTask<V?> GetAsync(K key, CancellationToken token = default)
    {
        return ValueTask.FromResult<V?>(_store[key]);
    }

    public override ValueTask<ISet<K>> KeysAsync(CancellationToken token = default)
    {
        return ValueTask.FromResult<ISet<K>>(_store.Keys.ToHashSet());
    }

    public override ValueTask LoadAsync(CancellationToken token = default)
    {
        return ValueTask.CompletedTask;
    }

    public override ValueTask PutAsync(K key, V value, CancellationToken token = default)
    {
        _store[key] = value;
        return ValueTask.CompletedTask;
    }

    public override ValueTask<IList<V>> ScanAsync(Func<K, bool> keyFilter, CancellationToken token = default)
    {
        var result = new List<V>();
        foreach (var item in _store)
        {
            if (keyFilter(item.Key))
            {
                result.Add(item.Value);
            }
        }
        return ValueTask.FromResult<IList<V>>(result);
    }
}