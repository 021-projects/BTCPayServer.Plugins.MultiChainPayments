using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Data;

namespace MultiChainPayments.Tests.TestDoubles;

public sealed class InMemoryVaultAssetStore : IVaultAssetStore
{
    private readonly List<VaultAsset> _watches = [];
    private readonly Dictionary<(ChainKey Chain, string RpcUrl, string NetworkId), long> _checkpoints = new();
    private readonly Dictionary<(ChainKey Chain, string RpcUrl, string NetworkId), List<PendingScanTransfer>>
        _pendingScanTransfers = new();
    private long _nextId = 1;
    private long _nextVaultId = 1;

    public int SaveCalls { get; private set; }
    public Func<VaultAsset, Exception?>? SaveFailure { get; set; }
    public Action<long>? OnSaveLastBlock { get; set; }

    public Task EnsureVaultAssets(
        string storeId, string invoiceId, ChainKey chainKey, string address, IEnumerable<AssetId> assets,
        DateTimeOffset expiresAt, DateTimeOffset? nextLifecycleCheckAt,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var asset in assets)
        {
            if (_watches.Any(watch => watch.ChainKey == chainKey &&
                    string.Equals(watch.Address, address, StringComparison.OrdinalIgnoreCase) &&
                    watch.Asset == asset.Key))
                continue;
            var existingVault = _watches.FirstOrDefault(watch =>
                watch.ChainKey == chainKey &&
                watch.StoreId == storeId &&
                watch.InvoiceId == invoiceId &&
                string.Equals(watch.Address, address, StringComparison.OrdinalIgnoreCase));
            var allocation = existingVault?.Vault ?? new Vault
            {
                Id = _nextVaultId++,
                StoreId = storeId,
                InvoiceId = invoiceId,
                ChainKey = chainKey,
                Address = address,
                StartBlock = 0
            };
            _watches.Add(new VaultAsset
            {
                Id = _nextId++,
                VaultId = allocation.Id,
                Vault = allocation,
                StoreId = storeId,
                InvoiceId = invoiceId,
                ChainKey = chainKey,
                Address = address,
                Asset = asset.Key,
                ExpiresAt = expiresAt,
                NextLifecycleCheckAt = nextLifecycleCheckAt,
                Tier = VaultAssetTier.Active
            });
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<VaultAsset>> GetOpenVaultAssets(ChainKey chainKey, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<VaultAsset>>(_watches.Where(watch =>
            watch.ChainKey == chainKey && watch.Tier != VaultAssetTier.Closed).Select(Clone).ToList());

    public Task<IReadOnlyList<VaultAsset>> GetOpenVaultAssets(
        ChainKey chainKey,
        IReadOnlyCollection<string> storeIds,
        CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<VaultAsset>>(_watches.Where(watch =>
            watch.ChainKey == chainKey && watch.Tier != VaultAssetTier.Closed &&
            storeIds.Contains(watch.StoreId, StringComparer.Ordinal)).Select(Clone).ToList());

    public Task<IReadOnlyList<VaultAsset>> GetDueLifecycleVaultAssets(
        ChainKey chainKey,
        DateTimeOffset checkAtOrBefore,
        CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<VaultAsset>>(_watches.Where(watch =>
            watch.ChainKey == chainKey && watch.Tier is VaultAssetTier.Active or VaultAssetTier.Grace &&
            (watch.NextLifecycleCheckAt is null || watch.NextLifecycleCheckAt <= checkAtOrBefore))
            .Select(Clone).ToList());

    public Task<IReadOnlyList<VaultAsset>> GetVaultAssets(string storeId, string invoiceId, ChainKey chainKey, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<VaultAsset>>(_watches.Where(watch =>
            watch.StoreId == storeId && watch.InvoiceId == invoiceId && watch.ChainKey == chainKey).Select(Clone).ToList());

    public Task Save(VaultAsset watch, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        SaveCalls++;
        if (SaveFailure?.Invoke(watch) is { } exception)
            throw exception;
        var index = _watches.FindIndex(existing => existing.Id == watch.Id);
        if (index < 0)
            throw new KeyNotFoundException($"VaultAsset {watch.Id} was not found.");
        _watches[index] = Clone(watch);
        return Task.CompletedTask;
    }

    public async Task SaveMany(IEnumerable<VaultAsset> watches, CancellationToken ct = default)
    {
        foreach (var watch in watches)
            await Save(watch, ct);
    }

    public Task SaveReconciliationStateMany(IEnumerable<VaultAsset> watches, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var watch in watches)
        {
            SaveCalls++;
            if (SaveFailure?.Invoke(watch) is { } exception)
                throw exception;
            var existing = Find(watch);
            existing.LastObservedBalance = watch.LastObservedBalance;
            existing.BalanceBlock = watch.BalanceBlock;
            existing.PaymentCount = watch.PaymentCount;
        }
        return Task.CompletedTask;
    }

    public Task SaveLifecycle(VaultAsset watch, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        SaveCalls++;
        if (SaveFailure?.Invoke(watch) is { } exception)
            throw exception;
        var existing = Find(watch);
        existing.NextLifecycleCheckAt = watch.NextLifecycleCheckAt;
        existing.Tier = watch.Tier;
        existing.ClosedAt = watch.ClosedAt;
        existing.CloseReason = watch.CloseReason;
        return Task.CompletedTask;
    }

    private VaultAsset Find(VaultAsset watch)
    {
        var existing = _watches.FirstOrDefault(candidate =>
            candidate.VaultId == watch.VaultId && candidate.Asset == watch.Asset);
        return existing ?? throw new KeyNotFoundException($"VaultAsset {watch.VaultId}/{watch.Asset} was not found.");
    }

    public Task<long?> GetLastBlock(ChainKey chainKey, string rpcUrl, string networkId, CancellationToken ct = default)
    {
        var key = (chainKey, rpcUrl, networkId);
        _checkpoints.TryGetValue(key, out var block);
        return Task.FromResult(_checkpoints.ContainsKey(key) ? (long?)block : null);
    }

    public Task SaveLastBlock(ChainKey chainKey, string rpcUrl, string networkId, long lastBlock, CancellationToken ct = default)
    {
        var checkpointKey = (chainKey, rpcUrl, networkId);
        _checkpoints[checkpointKey] = _checkpoints.TryGetValue(checkpointKey, out var current)
            ? Math.Max(current, lastBlock)
            : lastBlock;
        OnSaveLastBlock?.Invoke(lastBlock);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PendingScanTransfer>> GetPendingScanTransfers(
        ChainKey chainKey, string rpcUrl, string networkId, CancellationToken ct = default)
    {
        var key = (chainKey, rpcUrl, networkId);
        return Task.FromResult<IReadOnlyList<PendingScanTransfer>>(
            _pendingScanTransfers.GetValueOrDefault(key)?.ToArray() ?? []);
    }

    public Task SaveScanProgress(
        ChainKey chainKey,
        string rpcUrl,
        string networkId,
        long lastBlock,
        IReadOnlyList<PendingScanTransfer> transfers,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var key = (chainKey, rpcUrl, networkId);
        _checkpoints[key] = _checkpoints.TryGetValue(key, out var current)
            ? Math.Max(current, lastBlock)
            : lastBlock;
        if (!_pendingScanTransfers.TryGetValue(key, out var pending))
            _pendingScanTransfers[key] = pending = [];
        pending.AddRange(transfers.Except(pending));
        return Task.CompletedTask;
    }

    public Task ClearPendingScanTransfers(
        ChainKey chainKey, string rpcUrl, string networkId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _pendingScanTransfers.Remove((chainKey, rpcUrl, networkId));
        return Task.CompletedTask;
    }

    public Task RewindLastBlock(
        ChainKey chainKey,
        string rpcUrl,
        string networkId,
        long lastBlock,
        CancellationToken ct = default)
    {
        _checkpoints[(chainKey, rpcUrl, networkId)] = lastBlock;
        OnSaveLastBlock?.Invoke(lastBlock);
        return Task.CompletedTask;
    }

    public Task<bool> HasVaultAssetsForAsset(ChainKey chainKey, string asset, CancellationToken ct = default) =>
        Task.FromResult(_watches.Any(watch => watch.ChainKey == chainKey && watch.Asset == asset));

    public Task<int> DeleteClosedVaultAssetsBefore(ChainKey chainKey, DateTimeOffset closedBefore, CancellationToken ct = default)
    {
        var deleted = _watches.RemoveAll(watch =>
            watch.ChainKey == chainKey && watch.Tier == VaultAssetTier.Closed &&
            watch.LastObservedBalance.IsZero &&
            watch.ClosedAt is { } closedAt && closedAt < closedBefore);
        return Task.FromResult(deleted);
    }

    public Task<int> RetireDormantVaultAssets(
        ChainKey chainKey, DateTimeOffset dormantBefore, int maxDormantWatches,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var retired = _watches.Where(watch =>
                watch.ChainKey == chainKey && watch.Tier == VaultAssetTier.Dormant &&
                watch.ClosedAt <= dormantBefore)
            .ToList();
        foreach (var watch in retired)
            watch.Tier = VaultAssetTier.Closed;

        var overflow = _watches.Where(watch =>
                watch.ChainKey == chainKey && watch.Tier == VaultAssetTier.Dormant)
            .OrderByDescending(watch => watch.ClosedAt)
            .ThenBy(watch => watch.VaultId)
            .ThenBy(watch => watch.Asset, StringComparer.Ordinal)
            .Skip(maxDormantWatches)
            .ToList();
        foreach (var watch in overflow)
            watch.Tier = VaultAssetTier.Closed;

        return Task.FromResult(retired.Count);
    }

    private static VaultAsset Clone(VaultAsset watch) => new()
    {
        Id = watch.Id,
        VaultId = watch.VaultId,
        Vault = watch.Vault is null ? null! : new Vault
        {
            Id = watch.Vault.Id,
            StoreId = watch.Vault.StoreId,
            InvoiceId = watch.Vault.InvoiceId,
            ChainKey = watch.Vault.ChainKey,
            Address = watch.Vault.Address,
            StartBlock = watch.Vault.StartBlock
        },
        StoreId = watch.StoreId,
        InvoiceId = watch.InvoiceId,
        ChainKey = watch.ChainKey,
        Address = watch.Address,
        Asset = watch.Asset,
        LastObservedBalance = watch.LastObservedBalance,
        BalanceBlock = watch.BalanceBlock,
        PaymentCount = watch.PaymentCount,
        NextLifecycleCheckAt = watch.NextLifecycleCheckAt,
        Tier = watch.Tier,
        ExpiresAt = watch.ExpiresAt,
        ClosedAt = watch.ClosedAt,
        CloseReason = watch.CloseReason
    };
}
