using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Data;

namespace MultiChainPayments.Tests.TestDoubles;

public sealed class InMemoryVaultStore : IVaultStore
{
    private readonly Dictionary<(string StoreId, ChainKey Chain), VaultScope> _states = new();
    private readonly Dictionary<(string StoreId, string InvoiceId, ChainKey Chain), Vault> _allocations = new();
    private readonly object _allocationLock = new();

    public IReadOnlyCollection<Vault> Vaults => _allocations.Values;

    public Task<Vault?> GetVault(
        string storeId,
        string invoiceId,
        ChainKey chainKey,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _allocations.TryGetValue((storeId, invoiceId, chainKey), out var allocation);
        return Task.FromResult(allocation);
    }

    public Task<Vault?> GetOrCreateVault(
        string storeId,
        string invoiceId,
        ChainKey chainKey,
        string wallet,
        string expectedFactory,
        Func<long, Vault> createAllocation,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_allocationLock)
        {
            var key = (storeId, invoiceId, chainKey);
            if (_allocations.TryGetValue(key, out var existing))
                return Task.FromResult<Vault?>(existing);
            if (!_states.TryGetValue((storeId, chainKey), out var state) ||
                state.Wallet != wallet || state.Factory != expectedFactory)
                return Task.FromResult<Vault?>(null);

            var allocation = createAllocation(state.NextIndex);
            if (_allocations.Values.Any(row => row.ChainKey == allocation.ChainKey &&
                    ((row.Factory == allocation.Factory && row.Wallet == allocation.Wallet && row.Idx == allocation.Idx) ||
                     string.Equals(row.Address, allocation.Address, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException("Address already allocated.");

            _allocations.Add(key, allocation);
            state.NextIndex = checked(state.NextIndex + 1);
            return Task.FromResult<Vault?>(allocation);
        }
    }

    public Task<IReadOnlyList<BootstrapVault>> GetBootstrapVaults(
        IReadOnlyCollection<string> storeIds,
        IReadOnlyCollection<string> invoiceIds,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var stores = storeIds.ToHashSet(StringComparer.Ordinal);
        var invoices = invoiceIds.ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<BootstrapVault> allocations = _allocations.Values
            .Where(allocation => stores.Contains(allocation.StoreId) &&
                                 invoices.Contains(allocation.InvoiceId))
            .Select(allocation => new BootstrapVault(
                allocation.StoreId, allocation.InvoiceId, allocation.ChainKey, allocation.Address, []))
            .ToList();
        return Task.FromResult(allocations);
    }

    public Task<VaultScope?> GetScope(string storeId, ChainKey chainKey, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _states.TryGetValue((storeId, chainKey), out var state);
        return Task.FromResult(state);
    }

    public Task<bool> IsScopeAssignedToAnotherStore(
        string storeId,
        ChainKey chainKey,
        string wallet,
        string factory,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_states.Any(entry =>
            entry.Key.StoreId != storeId &&
            entry.Key.Chain == chainKey &&
            entry.Value.Wallet == wallet &&
            entry.Value.Factory == factory));
    }

    public Task<Vault> InsertAllocation(Vault allocation, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_allocationLock)
        {
            var key = (allocation.StoreId, allocation.InvoiceId, allocation.ChainKey);
            if (_allocations.TryGetValue(key, out var existing))
                return Task.FromResult(existing);
            if (_allocations.Values.Any(row => row.ChainKey == allocation.ChainKey &&
                    ((row.Factory == allocation.Factory && row.Wallet == allocation.Wallet && row.Idx == allocation.Idx) ||
                     string.Equals(row.Address, allocation.Address, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException("Address already allocated.");
            _allocations.Add(key, allocation);
            return Task.FromResult(allocation);
        }
    }

    public Task UpsertScope(VaultScope state, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_states.Any(entry =>
                entry.Key.StoreId != state.StoreId &&
                entry.Key.Chain == state.ChainKey &&
                entry.Value.Wallet == state.Wallet &&
                entry.Value.Factory == state.Factory))
            throw new VaultScopeConflictException();

        var key = (state.StoreId, state.ChainKey);
        if (_states.TryGetValue(key, out var existing) &&
            existing.Wallet == state.Wallet && existing.Factory == state.Factory)
            state.NextIndex = Math.Max(state.NextIndex, existing.NextIndex);
        _states[key] = state;
        return Task.CompletedTask;
    }

    public Task DeleteStoreData(string storeId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var key in _states.Keys.Where(key => key.StoreId == storeId).ToList())
            _states.Remove(key);
        foreach (var key in _allocations.Keys.Where(key => key.StoreId == storeId).ToList())
            _allocations.Remove(key);
        return Task.CompletedTask;
    }

    public Task<HashSet<string>> FilterAllocated(ChainKey chainKey, IReadOnlyCollection<string> addresses, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var lookup = addresses.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Task.FromResult(_allocations.Values.Where(row =>
                row.ChainKey == chainKey && lookup.Contains(row.Address))
            .Select(row => row.Address).ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

}
