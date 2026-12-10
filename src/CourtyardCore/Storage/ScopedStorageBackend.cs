namespace CourtyardCore.Storage;

public delegate string ScopeSupplier();

public static class ScopeSuppliers
{
    public static ScopeSupplier Fixed(string scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return () => scope;
    }

    public static ScopeSupplier OrElse(Func<string?> scope, string? fallback)
    {
        ArgumentNullException.ThrowIfNull(scope);

        if (fallback is null)
        {
            return () => scope()!;
        }

        return () => scope() ?? fallback;
    }
}

public class ScopedStorageBackend<V> : StorageBackendBase<string, V>, IStorageBackend<string, V>
{
    private readonly IStorageBackend<string, V> storageBackend;
    private readonly IScopeKeyCodec codec;
    private readonly ScopeSupplier currentScope;
    private readonly string defaultScope;
    private readonly SemaphoreSlim _migrationGate = new(1, 1);

    public ScopedStorageBackend(IStorageBackend<string, V> storageBackend, IScopeKeyCodec codec, ScopeSupplier currentScope, string defaultScope)
    {
        this.storageBackend = storageBackend ?? throw new ArgumentNullException(nameof(storageBackend));
        this.codec = codec ?? throw new ArgumentNullException(nameof(codec));
        this.currentScope = currentScope ?? throw new ArgumentNullException(nameof(currentScope));
        this.defaultScope = defaultScope;
    }

    protected virtual Task ScopeWrittenAsync(string scope, CancellationToken token)
    {
        return Task.CompletedTask;
    }

    protected virtual IStorageBackend<string, V> StorageBackend()
    {
        return storageBackend;
    }

    protected virtual IScopeKeyCodec Codec()
    {
        return codec;
    }

    public override ValueTask ClearAsync(CancellationToken token = default)
    {
        return storageBackend.ClearAsync(token);
    }

    public override ValueTask DeleteAsync(string key, CancellationToken token = default)
    {
        return DeleteInAsync(currentScope(), key, token);
    }

    public override ValueTask FlushAsync(CancellationToken token = default)
    {
        return storageBackend.FlushAsync(token);
    }

    public override async ValueTask<V?> GetAsync(string key, CancellationToken token = default)
    {
        var scope = currentScope();
        var scopedKey = codec.Prefix(scope) + key;
        var result = await storageBackend.GetAsync(scopedKey, token);
        if (result != null || !codec.MigratesOnRead(key))
        {
            return result;
        }

        await _migrationGate.WaitAsync(token);
        try
        {
            var movedByAnotherCall = await storageBackend.GetAsync(scopedKey, token);
            if (movedByAnotherCall is not null)
            {
                return movedByAnotherCall;
            }

            var legacyValue = await storageBackend.GetAsync(key, token);
            if (legacyValue is not null)
            {
                await storageBackend.PutAsync(scopedKey, legacyValue, token);
                await ScopeWrittenAsync(scope, token);
                await storageBackend.DeleteAsync(key, token);
            }

            return legacyValue;
        }
        finally
        {
            _migrationGate.Release();
        }
    }

    public override ValueTask<ISet<string>> KeysAsync(CancellationToken token = default)
    {
        return KeysInAsync(currentScope(), token);
    }

    public override ValueTask LoadAsync(CancellationToken token = default)
    {
        return storageBackend.LoadAsync(token);
    }

    public override ValueTask PutAsync(string key, V value, CancellationToken token = default)
    {
        return PutInAsync(currentScope(), key, value, token);
    }

    public override ValueTask<IList<V>> ScanAsync(Func<string, bool> keyFilter, CancellationToken token = default)
    {
        return ScanInAsync(currentScope(), keyFilter, token);
    }

    public async ValueTask<ISet<string>> KeysInAsync(string scope, CancellationToken token = default)
    {
        string prefix = codec.Prefix(scope);
        var keys = await storageBackend.KeysAsync(token);

        HashSet<string> result = [];
        foreach (var stored in keys.Where(p => p.StartsWith(prefix)))
        {
            result.Add(stored[(prefix.Length + 1)..]);
        }

        return result;
    }

    public async ValueTask PutInAsync(string scope, string key, V value, CancellationToken token = default)
    {
        await storageBackend.PutAsync(codec.Prefix(scope) + key, value, token);
        await ScopeWrittenAsync(scope, token);
    }

    public async ValueTask DeleteInAsync(string scope, string key, CancellationToken token = default)
    {
        await storageBackend.DeleteAsync(codec.Prefix(scope) + key, token);
    }

    public async ValueTask<V?> GetInAsync(string scope, string key, CancellationToken token = default)
    {
        return await storageBackend.GetAsync(codec.Prefix(scope) + key, token);
    }

    public async ValueTask<IList<V>> ScanInAsync(string scope, Func<string, bool> keyFilter, CancellationToken token = default)
    {
        string prefix = codec.Prefix(scope);
        return await storageBackend.ScanAsync(stored => stored.StartsWith(prefix) && keyFilter(stored[prefix.Length..]), token);
    }

    public override ValueTask ApplyAsync(StorageBatch<string, V> batch, CancellationToken token = default)
    {
        return ApplyInAsync(currentScope(), batch, token);
    }

    public async ValueTask ApplyInAsync(string scope, StorageBatch<string, V> batch, CancellationToken token = default)
    {
        if (batch == null || batch.IsEmpty())
        {
            return;
        }

        string prefix = codec.Prefix(scope);
        var puts = new Dictionary<string, V>();
        foreach (var item in batch.Puts)
        {
            puts[prefix + item.Key] = item.Value;
        }

        HashSet<string> deletes = [];
        foreach (var key in batch.Deletes)
        {
            deletes.Add(prefix + key);
        }

        await storageBackend.ApplyAsync(new StorageBatch<string, V>(puts, deletes), token);
        if (puts.Count != 0)
        {
            await ScopeWrittenAsync(scope, token);
        }
    }

    public string CurrentScope()
    {
        return currentScope();
    }

    private sealed class ScopeView(ScopedStorageBackend<V> outer, string scope) : StorageBackendBase<string, V>, IStorageBackend<string, V>
    {
        public override async ValueTask ClearAsync(CancellationToken token = default)
        {
            var keys = await KeysAsync(token);
            foreach (var key in keys)
            {
                await DeleteAsync(key, token);
            }
        }

        public override async ValueTask DeleteAsync(string key, CancellationToken token = default)
        {
            await outer.DeleteInAsync(scope, key, token);
        }

        public override ValueTask FlushAsync(CancellationToken token = default)
        {
            return outer.storageBackend.FlushAsync(token);
        }

        public override async ValueTask<V?> GetAsync(string key, CancellationToken token = default)
        {
            return await outer.GetInAsync(scope, key, token);
        }

        public override async ValueTask<ISet<string>> KeysAsync(CancellationToken token = default)
        {
            return await outer.KeysInAsync(scope, token);
        }

        public override async ValueTask LoadAsync(CancellationToken token = default)
        {
            await outer.storageBackend.LoadAsync(token);
        }

        public override async ValueTask PutAsync(string key, V value, CancellationToken token = default)
        {
            await outer.PutInAsync(scope, key, value, token);
        }

        public override async ValueTask<IList<V>> ScanAsync(Func<string, bool> keyFilter, CancellationToken token = default)
        {
            return await outer.ScanInAsync(scope, keyFilter, token);
        }

        public override async ValueTask ApplyAsync(StorageBatch<string, V> batch, CancellationToken token = default)
        {
            await outer.ApplyInAsync(scope, batch, token);
        }
    }
}