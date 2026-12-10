namespace Courtyard.Core.Storage;

using System.Collections.Concurrent;
using Courtyard.Core.Common;
using CourtyardCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

public class AccountAwareStorageBackend<V>(IStorageBackend<string, V> storageBackend, string defaultAccountId, ILogger<AccountAwareStorageBackend<V>> logger) : ScopedStorageBackend<V>(storageBackend, AwsAccountKeys.Instance, RequestAccount(defaultAccountId), defaultAccountId)
{
    private readonly ILogger<AccountAwareStorageBackend<V>> _logger = logger;
    private readonly ConcurrentDictionary<string, byte> _ownerAccounts = new();
    private readonly SemaphoreSlim _migrationGate = new(1, 1);
    private volatile bool _trackingOwners;
    private volatile bool _ownersComplete;

    public record AccountEntry<T>(string AccountId, string Key, T Value) { }

    private static ScopeSupplier RequestAccount(string defaultAccountId)
    {
        var requestContext = RequestContextAccessor.Current;
        if (requestContext == null)
        {
            return ScopeSuppliers.Fixed(defaultAccountId);
        }

        return ScopeSuppliers.OrElse(() =>
        {
            try
            {
                return requestContext.AccountId;
            }
            catch (Exception)
            {
                return null;
            }
        }, defaultAccountId);
    }

    public static AccountAwareStorageBackend<V> InMemory(string defaultAccountId)
    {
        return new AccountAwareStorageBackend<V>(new InMemoryStorage<string, V>(), defaultAccountId, NullLogger<AccountAwareStorageBackend<V>>.Instance);
    }

    public static bool HasAccountPrefix(String key)
    {
        return AwsAccountKeys.HasAccountPrefix(key);
    }

    public async Task<V?> GetForAccountAsync(string accountId, string key, CancellationToken token = default)
    {
        return await storageBackend.GetAsync(accountId + "/" + key, token);
    }

    public async Task<V?> GetLegacyForAccountAsync(string accountId, string key, CancellationToken token = default)
    {
        if (defaultAccountId.Equals(accountId) && !HasAccountPrefix(key))
        {
            return await storageBackend.GetAsync(key, token);
        }

        return default;
    }

    public static async Task<V?> GetInAccountAsync(IStorageBackend<string, V> store, string accountId, string key, CancellationToken token = default)
    {
        if (accountId != null && store is AccountAwareStorageBackend<V> aware)
        {
            return await aware.GetForAccountAsync(accountId, key, token);
        }
        return await store.GetAsync(key, token);
    }

    public static async Task<V?> ReadInAccountAsync(IStorageBackend<string, V> store, string accountId, string key, CancellationToken token = default)
    {
        if (accountId != null && store is AccountAwareStorageBackend<V> aware)
        {
            var result = await aware.GetForAccountAsync(accountId, key, token);
            result ??= await aware.GetLegacyForAccountAsync(accountId, key, token);
            return result;
        }

        return await store.GetAsync(key, token);
    }

    public static async Task<V?> ReadInAccountAsync(IStorageBackend<string, V> store, Dictionary<string, V> unstored, string accountId, string key, CancellationToken token = default)
    {
        return store == null ? unstored[key] : await ReadInAccountAsync(store, accountId, key, token);
    }

    public async Task<IList<V>> ScanForAccountAsync(string accountId, Func<string, bool> keyFilter, CancellationToken token = default)
    {
        var prefix = accountId + "/";
        return await storageBackend.ScanAsync(k => k.StartsWith(prefix) && keyFilter(k[prefix.Length..]), token);
    }

    public static async Task<IList<V>> ScanInAccountAsync(IStorageBackend<string, V> store, string accountId, Func<string, bool> keyFilter, CancellationToken token = default)
    {
        if (accountId != null && store is AccountAwareStorageBackend<V> aware)
        {
            return await aware.ScanForAccountAsync(accountId, keyFilter, token);
        }
        return await store.ScanAsync(keyFilter, token);
    }

    private string OwnerOf(string rawKey)
    {
        return HasAccountPrefix(rawKey) ? rawKey[..12] : defaultAccountId;
    }

    public async Task<ISet<string>> KeysIncludingLegacyForAccountAsync(string accountId, Func<string, bool> keyFilter, CancellationToken token = default)
    {
        var keys = new HashSet<string>();
        foreach (var rawKey in await storageBackend.KeysAsync(token))
        {
            if (!accountId.Equals(OwnerOf(rawKey)))
            {
                continue;
            }
            var key = HasAccountPrefix(rawKey) ? rawKey[13..] : rawKey;
            if (keyFilter(key))
            {
                keys.Add(key);
            }
        }
        return keys;
    }


    public static async Task<IList<V>> ReadAllInAccountAsync(IStorageBackend<String, V> store, string accountId, Func<string, bool> keyFilter, CancellationToken token = default)
    {
        if (accountId != null && store is AccountAwareStorageBackend<V> aware)
        {
            var result = new List<V>();
            foreach (var key in await aware.KeysIncludingLegacyForAccountAsync(accountId, keyFilter, token))
            {
                var item = await ReadInAccountAsync(store, accountId, key, token);
                if (item != null)
                {
                    result.Add(item);
                }
            }
            return result;
        }
        return await store.ScanAsync(keyFilter, token);
    }


    public async Task<List<AccountEntry<V>>> ScanAllAccountEntriesAsync(Func<string, bool> keyFilter, CancellationToken token = default)
    {
        List<AccountEntry<V>> result = [];
        foreach (var rawKey in await storageBackend.KeysAsync(token))
        {
            var accountId = OwnerOf(rawKey);
            var logicalKey = HasAccountPrefix(rawKey) ? rawKey[13..] : rawKey;
            if (!keyFilter(logicalKey))
            {
                continue;
            }

            var value = await storageBackend.GetAsync(rawKey, token);
            if (value == null)
            {
                continue;
            }

            result.Add(new AccountEntry<V>(accountId, logicalKey, value));
        }

        return result;
    }

    public static async Task<List<AccountEntry<V>>> EntriesInEveryAccountAsync(IStorageBackend<string, V> store, string defaultAccountId, Func<string, bool> keyFilter, CancellationToken token = default)
    {
        if (store is AccountAwareStorageBackend<V> aware)
        {
            return await aware.ScanAllAccountEntriesAsync(keyFilter, token);
        }
        List<AccountEntry<V>> entries = [];
        foreach (var key in await store.KeysAsync(token))
        {
            if (keyFilter(key))
            {
                var value = await store.GetAsync(key, token);
                if (value == null)
                {
                    continue;
                }

                entries.Add(new AccountEntry<V>(defaultAccountId, key, value));
            }
        }
        return entries;
    }

    public static async Task<IList<V>> ValuesInEveryAccountAsync(IStorageBackend<string, V> store, Func<string, bool> keyFilter, CancellationToken token = default)
    {
        if (store is AccountAwareStorageBackend<V> aware)
        {
            return [.. (await aware.ScanAllAccountEntriesAsync(keyFilter)).Select(i => i.Value)];
        }
        return await store.ScanAsync(keyFilter, token);
    }

    protected override Task ScopeWrittenAsync(string accountId, CancellationToken token = default)
    {
        if (_trackingOwners && !_ownerAccounts.ContainsKey(accountId))
        {
            _ownerAccounts[accountId] = 0;
        }
        return Task.CompletedTask;
    }

    public async Task PutForAccountAsync(string accountId, string key, V value, CancellationToken token = default)
    {
        await storageBackend.PutAsync(accountId + "/" + key, value, token);
        await ScopeWrittenAsync(accountId, token);
    }


    public static async Task PutInAccountAsync(IStorageBackend<string, V> store, string accountId, string key, V value, CancellationToken token = default)
    {
        if (accountId != null && store is AccountAwareStorageBackend<V> aware)
        {
            await aware.PutForAccountAsync(accountId, key, value, token);
        }
        else
        {
            await store.PutAsync(key, value, token);
        }
    }

    public async Task DeleteForAccountAsync(string accountId, string key, CancellationToken token = default)
    {
        await storageBackend.DeleteAsync(accountId + "/" + key, token);
    }

    public static async Task DeleteInAccountAsync(IStorageBackend<string, V> store, string accountId, string key, CancellationToken token = default)
    {
        if (accountId != null && store is AccountAwareStorageBackend<V> aware)
        {
            await aware.DeleteForAccountAsync(accountId, key, token);
        }
        else
        {
            await store.DeleteAsync(key, token);
        }
    }

    public async ValueTask PutAllForAccountAsync(string accountId, IDictionary<string, V> entries, CancellationToken token = default)
    {
        var prefix = accountId + "/";
        var prefixedEntries = new Dictionary<string, V>();
        foreach (var item in entries)
        {
            prefixedEntries[prefix + item.Key] = item.Value;
        }

        await storageBackend.PutAllAsync(prefixedEntries, token);
        await ScopeWrittenAsync(accountId, token);
    }

    public override async ValueTask PutAllAsync(IDictionary<string, V> entries, CancellationToken token = default)
    {
        await PutAllForAccountAsync(CurrentScope(), entries, token);
    }

    // PS: There is no legacy data in the system, so such a complicated process shouldn't have been necessary.
    public async ValueTask ApplyRemovingLegacy(StorageBatch<string, V> batch, ISet<string> legacyKeys, CancellationToken token = default)
    {
        if (legacyKeys == null || legacyKeys.Count == 0)
        {
            await ApplyAsync(batch, token);
            return;
        }

        // hande  legacy data
        var accountId = CurrentScope();
        var prefix = Codec().Prefix(accountId);
        var prefixedPuts = new Dictionary<string, V>();
        foreach (var item in batch.Puts)
        {
            prefixedPuts[prefix + item.Key] = item.Value;
        }
        var prefixedDeletes = new HashSet<string>();
        foreach (var key in batch.Deletes)
        {
            prefixedDeletes.Add(prefix + key);
        }
        foreach (var key in legacyKeys)
        {
            prefixedDeletes.Add(key);
        }
        await storageBackend.ApplyAsync(StorageBatch<string, V>.Of(prefixedPuts, prefixedDeletes), token);
        if (prefixedPuts.Count != 0)
        {
            await ScopeWrittenAsync(accountId, token);
        }
    }

    public async Task PutAllAtomicallyForAccountAsync(string accountId, Dictionary<string, V> entries, CancellationToken token = default)
    {
        await ApplyInAsync(accountId, StorageBatch<string, V>.FromPuts(entries), token);
    }

    private async Task AddOwnersFromKeysAsync(CancellationToken token = default)
    {
        foreach (var rawKey in await storageBackend.KeysAsync(token))
        {
            int slash = rawKey.IndexOf('/');
            if (slash > 0)
            {
                _ownerAccounts[rawKey[..slash]] = 0;
            }
        }
    }

    public override async ValueTask LoadAsync(CancellationToken token = default)
    {
        await base.LoadAsync(token);
        if (_trackingOwners)
        {
            await AddOwnersFromKeysAsync(token);
        }
    }

    public async Task<IList<V>> ScanAllAccountsAsync(CancellationToken token = default)
    {
        return await storageBackend.ScanAsync(k => true, token);
    }

    public async Task<bool> IsEmptyInAllAccountsAsync(CancellationToken token = default)
    {
        return await storageBackend.IsEmptyAsync(token);
    }

    public async Task<int> DeleteAllAccountsMatchingAsync(Func<V, bool> valueFilter, CancellationToken token = default)
    {
        int removed = 0;
        foreach (var rawKey in await storageBackend.KeysAsync(token))
        {
            var value = await storageBackend.GetAsync(rawKey, token);
            if (value == null || !valueFilter(value))
            {
                continue;
            }
            await storageBackend.DeleteAsync(rawKey, token);
            removed++;
        }
        return removed;
    }


    public async Task<Dictionary<string, V>> ScanAllAccountsWithRawKeysAsync(CancellationToken token = default)
    {
        var result = new Dictionary<string, V>();
        foreach (var rawKey in await storageBackend.KeysAsync(token))
        {
            var value = await storageBackend.GetAsync(rawKey, token);
            if (value != null)
            {
                result[rawKey] = value;
            }
        }
        return result;
    }

    public async Task ForEachKeyInAllAccountsAsync(Action<string, string> accountAndKey, CancellationToken token = default)
    {
        foreach (var rawKey in await storageBackend.KeysAsync(token))
        {
            accountAndKey(OwnerOf(rawKey), HasAccountPrefix(rawKey) ? rawKey[13..] : rawKey);
        }
    }

    private async Task MigrateLegacyEntriesCoreAsync(
    string accountId,
    Func<string, bool> legacyKeyFilter,
    Func<string, V, string> destinationKey,
    Func<V, bool> legacyOwner,
    CancellationToken token)
    {
        var keys = await storageBackend.KeysAsync(token).ConfigureAwait(false);
        foreach (var rawKey in keys)
        {
            token.ThrowIfCancellationRequested();

            var prefixed = HasAccountPrefix(rawKey);
            if (!accountId.Equals(OwnerOf(rawKey)))
            {
                continue;
            }

            var logicalKey = prefixed ? rawKey[13..] : rawKey;
            if (!legacyKeyFilter(logicalKey))
            {
                continue;
            }

            var value = await storageBackend.GetAsync(rawKey, token).ConfigureAwait(false);
            if (value == null || !legacyOwner(value))
            {
                continue;
            }

            var newLogicalKey = destinationKey(logicalKey, value);
            if (newLogicalKey == null)
            {
                continue;
            }

            var destination = accountId + "/" + newLogicalKey;
            if (!destination.Equals(rawKey))
            {
                var item = await storageBackend.GetAsync(destination, token).ConfigureAwait(false);
                if (item == null)
                {
                    await storageBackend.PutAsync(destination, value, token).ConfigureAwait(false);
                    await ScopeWrittenAsync(accountId, token).ConfigureAwait(false);
                }
                else
                {
                    _logger.LogInformation(
                        "Legacy storage migration skipped stale value at {rawKey}; destination {destination} already exists",
                        rawKey,
                        destination);
                }

                await storageBackend.DeleteAsync(rawKey, token).ConfigureAwait(false);
            }
        }
    }

    public async Task MigrateLegacyEntriesAsync(
        string accountId,
        Func<string, bool> legacyKeyFilter,
        Func<V, string> destinationKey,
        Func<V, bool> legacyOwner,
        CancellationToken token = default)
    {
        await _migrationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await MigrateLegacyEntriesCoreAsync(
                accountId,
                legacyKeyFilter,
                (_, value) => destinationKey(value),
                legacyOwner,
                token).ConfigureAwait(false);
        }
        finally
        {
            _migrationGate.Release();
        }
    }

    public async Task MoveLegacyEntriesToTheDefaultAccountAsync(CancellationToken token = default)
    {
        await _migrationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await MigrateLegacyEntriesCoreAsync(
                defaultAccountId,
                _ => true,
                (key, _) => key,
                _ => true,
                token).ConfigureAwait(false);
        }
        finally
        {
            _migrationGate.Release();
        }
    }

    public Task MigrateLegacyEntriesInAllAccountsAsync(
        Func<string, bool> legacyKeyFilter,
        Func<V, string> destinationKey,
        CancellationToken token = default)
    {
        return MigrateLegacyEntriesInAllAccountsAsync(
            legacyKeyFilter,
            destinationKey,
            (_, _) => true,
            token);
    }

    public async Task MigrateLegacyEntriesInAllAccountsAsync(
        Func<string, bool> legacyKeyFilter,
        Func<V, string> destinationKey,
        Func<string, V, bool> legacyOwner,
        CancellationToken token = default)
    {
        await _migrationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var keys = await storageBackend.KeysAsync(token).ConfigureAwait(false);
            var accounts = new HashSet<string>();
            foreach (var rawKey in keys)
            {
                accounts.Add(OwnerOf(rawKey));
            }

            foreach (var accountId in accounts)
            {
                await MigrateLegacyEntriesCoreAsync(
                    accountId,
                    legacyKeyFilter,
                    (_, value) => destinationKey(value),
                    value => legacyOwner(accountId, value),
                    token).ConfigureAwait(false);
            }
        }
        finally
        {
            _migrationGate.Release();
        }
    }

    public async Task MigrateLegacyEntriesToRegionsAsync(
            Func<string, bool> legacyKeyFilter,
            string defaultRegion,
            Func<string, V, ISet<string>> regionsUsing,
            Func<string, V, string> keyIn,
            Func<V, V> copy,
            CancellationToken token = default)
    {
        foreach (var entry in await ScanAllAccountEntriesAsync(legacyKeyFilter, token))
        {
            foreach (var region in regionsUsing(entry.AccountId, entry.Value))
            {
                var key = keyIn(region, entry.Value);
                if (!region.Equals(defaultRegion) && key != null)
                {
                    var item = await GetForAccountAsync(entry.AccountId, key, token);
                    if (item != null)
                    {
                        await PutForAccountAsync(entry.AccountId, key, copy(entry.Value), token);
                    }

                }
            }
        }
        await MigrateLegacyEntriesInAllAccountsAsync(legacyKeyFilter, value => keyIn(defaultRegion, value), token);
    }

    public async Task<IDictionary<string, V>> ScanAllAccountsAsMapAsync(CancellationToken token = default)
    {
        var result = new Dictionary<string, V>();
        foreach (var rawKey in await storageBackend.KeysAsync(token))
        {
            var slash = rawKey.IndexOf('/');
            if (slash < 0)
            {
                continue;
            }
            var logicalKey = rawKey[(slash + 1)..];
            var item = await storageBackend.GetAsync(rawKey, token);
            if (item != null)
            {
                result[logicalKey] = item;
            }
        }
        return result;
    }
}