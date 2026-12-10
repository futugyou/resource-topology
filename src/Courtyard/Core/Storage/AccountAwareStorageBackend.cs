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
    public record OwnedEntry<T>(string Account, T Value) { }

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

    public async Task<IDictionary<string, V>> ScanAllAccountsRawAsync(CancellationToken token = default)
    {
        await _migrationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var result = new Dictionary<string, V>();
            foreach (var rawKey in await storageBackend.KeysAsync(token).ConfigureAwait(false))
            {
                if (rawKey.IndexOf('/') >= 0)
                {
                    var item = await storageBackend.GetAsync(rawKey, token).ConfigureAwait(false);
                    if (item != null)
                    {
                        result[rawKey] = item;
                    }
                }
            }
            await MigrateLegacyEntriesCoreAsync(defaultAccountId, key => key.IndexOf('/') < 0, (key, value) => key, value => true, token);
            foreach (var rawKey in await storageBackend.KeysAsync(token).ConfigureAwait(false))
            {
                if (rawKey.IndexOf('/') >= 0)
                {
                    var item = await storageBackend.GetAsync(rawKey, token).ConfigureAwait(false);
                    if (item != null)
                    {
                        result[rawKey] = item;
                    }
                }
            }
            return result;
        }
        finally
        {
            _migrationGate.Release();
        }
    }

    public async Task<V?> GetForAccountMigratingLegacyAsync(string accountId, string key, Func<V, bool> legacyOwner, CancellationToken token = default)
    {
        await _migrationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {

            var scoped = await GetForAccountAsync(accountId, key, token);
            if (scoped != null || HasAccountPrefix(key))
            {
                return scoped;
            }
            var legacy = await storageBackend.GetAsync(key, token).ConfigureAwait(false);
            if (legacy == null || !legacyOwner(legacy))
            {
                return default;
            }
            await storageBackend.PutAsync(accountId + "/" + key, legacy, token).ConfigureAwait(false);
            await ScopeWrittenAsync(accountId, token);
            await storageBackend.DeleteAsync(key, token);
            return legacy;
        }
        finally
        {
            _migrationGate.Release();
        }
    }

    private static ISet<string> LegacyCandidates(string accountId, string key, List<string> legacyKeys, bool includeUnscopedLegacyKeys)
    {
        var candidates = new HashSet<string>();
        if (includeUnscopedLegacyKeys)
        {
            candidates.Add(key);
        }
        if (legacyKeys != null)
        {
            foreach (var legacyKey in legacyKeys)
            {
                if (string.IsNullOrEmpty(legacyKey))
                {
                    continue;
                }
                candidates.Add(accountId + "/" + legacyKey);
                if (includeUnscopedLegacyKeys)
                {
                    candidates.Add(legacyKey);
                }
            }
        }
        candidates.Remove(accountId + "/" + key);
        return candidates;
    }

    public async Task<V?> GetForAccountMigratingLegacyKeysAsync(string accountId, string key, List<string> legacyKeys, Func<V, bool> legacyOwner, bool includeUnscopedLegacyKeys, CancellationToken token = default)
    {
        await _migrationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var destinationKey = accountId + "/" + key;
            var candidates = LegacyCandidates(accountId, key, legacyKeys, includeUnscopedLegacyKeys);
            var scoped = await storageBackend.GetAsync(destinationKey, token);
            if (scoped != null)
            {
                if (!legacyOwner(scoped))
                {
                    return default;
                }
                foreach (var candidateKey in candidates)
                {
                    var item = await storageBackend.GetAsync(candidateKey, token);
                    if (item != null && legacyOwner(item))
                    {
                        await storageBackend.DeleteAsync(candidateKey, token);
                    }
                }
                return scoped;
            }

            foreach (var candidateKey in candidates)
            {
                var legacy = await storageBackend.GetAsync(candidateKey, token);
                if (legacy == null || !legacyOwner(legacy))
                {
                    continue;
                }
                await storageBackend.PutAsync(destinationKey, legacy, token);
                await ScopeWrittenAsync(accountId, token);
                await storageBackend.DeleteAsync(candidateKey, token);
                return legacy;
            }
            return default;
        }
        finally
        {
            _migrationGate.Release();
        }
    }

    public async Task<V?> GetForAccountMigratingLegacyKeysAsync(string accountId, string key, List<string> legacyKeys, Func<V, bool> legacyOwner, CancellationToken token = default)
    {
        return await GetForAccountMigratingLegacyKeysAsync(accountId, key, legacyKeys, legacyOwner, true, token);
    }

    public async Task<V?> GetForAccountWithLegacyKeysAsync(string accountId, string key, List<string> legacyKeys, Func<V, bool> legacyOwner, CancellationToken token = default)
    {
        await _migrationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var scoped = await storageBackend.GetAsync(accountId + "/" + key, token).ConfigureAwait(false);
            if (scoped != null && legacyOwner(scoped))
            {
                return scoped;
            }
            foreach (var candidateKey in LegacyCandidates(accountId, key, legacyKeys, true))
            {
                var legacy = await storageBackend.GetAsync(candidateKey, token).ConfigureAwait(false);
                if (legacy != null && legacyOwner(legacy))
                {
                    return legacy;
                }
            }
            return default;
        }
        finally
        {
            _migrationGate.Release();
        }
    }

    public async Task DeleteMatchingIncludingLegacyAtomicallyAsync(Func<string, bool> keyFilter, Func<V, bool> valueFilter, CancellationToken token = default)
    {
        await _migrationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var account = CurrentScope();
            var accountPrefix = account + "/";
            var rawKeys = new HashSet<string>();
            foreach (var rawKey in await storageBackend.KeysAsync(token).ConfigureAwait(false))
            {
                var prefixed = HasAccountPrefix(rawKey);
                var owned = prefixed ? rawKey.StartsWith(accountPrefix) : defaultAccountId.Equals(account);
                if (owned)
                {
                    var key = prefixed ? rawKey[accountPrefix.Length..] : rawKey;
                    if (keyFilter(key))
                    {
                        var item = await storageBackend.GetAsync(rawKey, token).ConfigureAwait(false);
                        if (item != null && valueFilter(item))
                        {
                            rawKeys.Add(rawKey);
                        }
                    }
                }
            }
            await storageBackend.ApplyAsync(StorageBatch<string, V>.FromDeletes(rawKeys), token).ConfigureAwait(false);
        }
        finally
        {
            _migrationGate.Release();
        }
    }

    public async Task DeleteMatchingIncludingLegacyAtomicallyAsync(Func<V, bool> valueFilter, CancellationToken token = default)
    {
        await DeleteMatchingIncludingLegacyAtomicallyAsync(key => true, valueFilter, token);
    }

    public async Task DeleteAllAtomicallyForAccountsAsync(Dictionary<string, ISet<string>> keysByAccount, CancellationToken token = default)
    {
        var rawKeys = new HashSet<string>();
        foreach (var item in keysByAccount)
        {
            foreach (var key in item.Value)
            {
                rawKeys.Add(item.Key + "/" + key);
            }
        }
        await storageBackend.ApplyAsync(StorageBatch<string, V>.FromDeletes(rawKeys), token);
    }

    public bool IsInMemory()
    {
        return storageBackend is InMemoryStorage<string, V>;
    }

    public async Task DeleteRawAsync(string rawKey, CancellationToken token = default)
    {
        await storageBackend.DeleteAsync(rawKey, token);
    }

    public async Task<IList<V>> ScanRawAsync(Func<string, bool> rawKeyFilter, CancellationToken token = default)
    {
        return await storageBackend.ScanAsync(rawKeyFilter, token);
    }

    public static string RawKey(string accountId, string key)
    {
        return accountId + "/" + key;
    }


    public async Task<IList<V>> ScanUnscopedLegacyAsync(Func<V, bool> legacyOwner, CancellationToken token = default)
    {
        var lists = await storageBackend.ScanAsync(k => !k.Contains("/"), token);
        return [.. lists.Where(p => legacyOwner(p))];
    }

    public async Task<ISet<string>> KeysForAccountAsync(string accountId, CancellationToken token = default)
    {
        var prefix = accountId + "/";
        return (await storageBackend.KeysAsync(token)).Where(k => k.StartsWith(prefix)).Select(p => p[prefix.Length..]).Distinct().ToHashSet();
    }

    public async Task<V?> FindAnyAccountAsync(string key, CancellationToken token = default)
    {
        var entry = await FindAnyAccountEntryAsync(key, token);
        if (entry == null)
        {
            return default;
        }
        return entry.Value;
    }

    private async Task StartTrackingOwnersAsync(CancellationToken token = default)
    {
        await _migrationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_ownersComplete)
            {
                return;
            }
            _trackingOwners = true;
            await AddOwnersFromKeysAsync(token);
            _ownersComplete = true;
        }
        finally
        {
            _migrationGate.Release();
        }
    }

    public async Task<OwnedEntry<V>?> FindAnyAccountEntryAsync(string key, CancellationToken token = default)
    {
        var callerAccount = CurrentScope();
        var own = await storageBackend.GetAsync(callerAccount + "/" + key, token);
        // get locks the store on a miss, so call it only when there is legacy data to migrate
        own ??= await storageBackend.GetAsync(key, token);
        if (own != null)
        {
            return new OwnedEntry<V>(callerAccount, own);
        }
        if (!_ownersComplete)
        {
            await StartTrackingOwnersAsync(token);
        }
        foreach (var account in _ownerAccounts)
        {
            var value = await storageBackend.GetAsync(account.Key + "/" + key, token);
            if (value != null)
            {
                return new OwnedEntry<V>(account.Key, value);
            }
        }
        return default;
    }
    public async Task<List<AccountEntry<V>>> FindAllAccountEntriesAsync(string key, CancellationToken token = default)
    {
        if (!_ownersComplete)
        {
            await StartTrackingOwnersAsync(token);
        }
        var result = new List<AccountEntry<V>>();
        if (!HasAccountPrefix(key))
        {
            var value = await storageBackend.GetAsync(key, token);
            if (value != null)
            {
                result.Add(new AccountEntry<V>(defaultAccountId, key, value));
            }
        }
        foreach (var account in _ownerAccounts)
        {
            var rawKey = account.Key + "/" + key;
            if (HasAccountPrefix(rawKey))
            {
                var value = await storageBackend.GetAsync(rawKey, token);
                if (value != null)
                {
                    result.Add(new AccountEntry<V>(account.Key, key, value));
                }
            }
        }
        return result;
    }

    public string SccountId()
    {
        return CurrentScope();
    }

    public string DefaultAccountId()
    {
        return defaultAccountId;
    }

    public bool WritesEntries()
    {
        return storageBackend.GetType()
         .GetInterfaces()
         .Any(x => x.IsGenericType &&
                   x.GetGenericTypeDefinition() == typeof(IMapEntryWriter<>));
    }

    public async Task PutEntryAsync<E>(string key, string entryKey, E entryValue, CancellationToken token = default)
    {
        await PutEntryForAccountAsync(CurrentScope(), key, entryKey, entryValue, token);
    }

    public async Task RemoveEntryAsync(string key, string entryKey, CancellationToken token = default)
    {
        await RemoveEntryForAccountAsync(CurrentScope(), key, entryKey, token);
    }

    public async Task PutEntryForAccountAsync<E>(string accountId, string key, string entryKey, E entryValue, CancellationToken token = default)
    {
        await EntryWriter<E>().PutEntryAsync(accountId + "/" + key, entryKey, entryValue, token);
        await ScopeWrittenAsync(accountId, token);
    }

    public async Task RemoveEntryForAccountAsync(string accountId, string key, string entryKey, CancellationToken token = default)
    {
        if (storageBackend is not IMapEntryRemover remover)
        {
            throw new NotSupportedException("This store does not persist single map entries");
        }
        await remover.RemoveEntryAsync(accountId + "/" + key, entryKey, token);
    }

    private IMapEntryWriter<E> EntryWriter<E>()
    {
        if (storageBackend is IMapEntryWriter<E> writer)
        {
            return writer;
        }
        throw new NotSupportedException("This store does not persist single map entries");
    }
}