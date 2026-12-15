// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Chains;

namespace BTCPayServer.Plugins.MultiChainPayments.Data;

public interface IVaultStore
{
    Task<Vault?> GetVault(
        string storeId,
        string invoiceId,
        ChainKey chainKey,
        CancellationToken ct = default);
    Task<Vault?> GetOrCreateVault(
        string storeId,
        string invoiceId,
        ChainKey chainKey,
        string wallet,
        string expectedFactory,
        Func<long, Vault> createAllocation,
        CancellationToken ct = default);
    Task<IReadOnlyList<BootstrapVault>> GetBootstrapVaults(
        IReadOnlyCollection<string> storeIds,
        IReadOnlyCollection<string> invoiceIds,
        CancellationToken ct = default);
    Task<VaultScope?> GetScope(string storeId, ChainKey chainKey, CancellationToken ct = default);
    Task<bool> IsScopeAssignedToAnotherStore(
        string storeId,
        ChainKey chainKey,
        string wallet,
        string factory,
        CancellationToken ct = default);
    Task UpsertScope(VaultScope state, CancellationToken ct = default);
    Task DeleteStoreData(string storeId, CancellationToken ct = default);
    Task<HashSet<string>> FilterAllocated(ChainKey chainKey, IReadOnlyCollection<string> addresses, CancellationToken ct = default);
}

public sealed class VaultScopeConflictException()
    : InvalidOperationException(ConflictMessage)
{
    public const string ConflictMessage =
        "This wallet and factory combination is already assigned to another store on this network. Use a different wallet.";
}

public sealed record BootstrapVault(
    string StoreId,
    string InvoiceId,
    ChainKey ChainKey,
    string Address,
    IReadOnlyCollection<string> Assets);

public interface IVaultAssetStore
{
    Task EnsureVaultAssets(
        string storeId,
        string invoiceId,
        ChainKey chainKey,
        string address,
        IEnumerable<AssetId> assets,
        DateTimeOffset expiresAt,
        DateTimeOffset? nextLifecycleCheckAt,
        CancellationToken ct = default);
    Task<IReadOnlyList<VaultAsset>> GetOpenVaultAssets(ChainKey chainKey, CancellationToken ct = default);
    Task<IReadOnlyList<VaultAsset>> GetOpenVaultAssets(
        ChainKey chainKey,
        IReadOnlyCollection<string> storeIds,
        CancellationToken ct = default);
    Task<IReadOnlyList<VaultAsset>> GetDueLifecycleVaultAssets(
        ChainKey chainKey,
        DateTimeOffset checkAtOrBefore,
        CancellationToken ct = default);
    Task Save(VaultAsset watch, CancellationToken ct = default);
    Task SaveMany(IEnumerable<VaultAsset> watches, CancellationToken ct = default);
    /// <summary>Persists only balance observations and payment counts; lifecycle fields are left untouched.</summary>
    Task SaveReconciliationStateMany(IEnumerable<VaultAsset> watches, CancellationToken ct = default);
    /// <summary>Persists only lifecycle scheduling and tier/closure fields; balance fields are left untouched.</summary>
    Task SaveLifecycle(VaultAsset watch, CancellationToken ct = default);
    Task<long?> GetLastBlock(ChainKey chainKey, string rpcUrl, string networkId, CancellationToken ct = default);
    Task SaveLastBlock(ChainKey chainKey, string rpcUrl, string networkId, long lastBlock, CancellationToken ct = default);
    Task<IReadOnlyList<PendingScanTransfer>> GetPendingScanTransfers(
        ChainKey chainKey, string rpcUrl, string networkId, CancellationToken ct = default);
    Task SaveScanProgress(
        ChainKey chainKey,
        string rpcUrl,
        string networkId,
        long lastBlock,
        IReadOnlyList<PendingScanTransfer> transfers,
        CancellationToken ct = default);
    Task ClearPendingScanTransfers(
        ChainKey chainKey, string rpcUrl, string networkId, CancellationToken ct = default);
    Task RewindLastBlock(
        ChainKey chainKey, string rpcUrl, string networkId, long lastBlock, CancellationToken ct = default);
    Task<bool> HasVaultAssetsForAsset(ChainKey chainKey, string asset, CancellationToken ct = default);
    Task<int> DeleteClosedVaultAssetsBefore(ChainKey chainKey, DateTimeOffset closedBefore, CancellationToken ct = default);
    Task<int> RetireDormantVaultAssets(
        ChainKey chainKey,
        DateTimeOffset dormantBefore,
        int maxDormantWatches,
        CancellationToken ct = default);
}

public sealed record PendingScanTransfer(
    long BlockNumber,
    string Address,
    string AssetKey,
    string? TransactionHash,
    long? TransferIndex,
    BigInteger? Value);

public interface IStoreEndpointStore
{
    Task<StoreEndpoint?> GetEndpoint(string storeId, ChainKey chainKey, CancellationToken ct = default);
    Task UpsertEndpoint(StoreEndpoint endpoint, CancellationToken ct = default);
    Task DeleteEndpoint(string storeId, ChainKey chainKey, CancellationToken ct = default);
}
