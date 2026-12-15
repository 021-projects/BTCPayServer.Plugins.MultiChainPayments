// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.MultiChainPayments.Data;

public sealed class EfVaultAssetStore(IDbContextFactory<MultiChainPaymentsDbContext> factory) : IVaultAssetStore
{
    public async Task EnsureVaultAssets(
        string storeId,
        string invoiceId,
        ChainKey chainKey,
        string address,
        IEnumerable<AssetId> assets,
        DateTimeOffset expiresAt,
        DateTimeOffset? nextLifecycleCheckAt,
        CancellationToken ct = default)
    {
        var assetKeys = assets.Select(asset => asset.Key).Distinct(StringComparer.Ordinal).ToArray();
        if (assetKeys.Length == 0)
            return;

        await using var db = await factory.CreateDbContextAsync(ct);
        var vaultId = await db.Vaults.AsNoTracking()
            .Where(vault => vault.Scope.StoreId == storeId &&
                            vault.Scope.ChainKey == chainKey &&
                            vault.InvoiceId == invoiceId &&
                            vault.Address == address)
            .Select(vault => (long?)vault.Id)
            .FirstOrDefaultAsync(ct);
        if (vaultId is null)
            throw new InvalidOperationException($"Vault for invoice {invoiceId} on chain {chainKey} was not found.");

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO multichainpayments.vault_asset AS asset
                (vault_id, asset, observed_balance, balance_block, payment_count, tier, next_lifecycle_check_at,
                 expires_at)
            SELECT {vaultId.Value}, asset_key, 0, 0, 0, {(short)VaultAssetTier.Active},
                   {nextLifecycleCheckAt?.ToUniversalTime()}, {expiresAt.ToUniversalTime()}
            FROM unnest({assetKeys}) AS assets(asset_key)
            ON CONFLICT (vault_id, asset) DO UPDATE
                SET expires_at = GREATEST(asset.expires_at, EXCLUDED.expires_at)
            """, ct);
    }

    public async Task<IReadOnlyList<VaultAsset>> GetOpenVaultAssets(ChainKey chainKey, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.VaultAssets.AsNoTracking()
            .Include(asset => asset.Vault).ThenInclude(vault => vault.Scope)
            .Where(asset => asset.Vault.Scope.ChainKey == chainKey && asset.Tier != VaultAssetTier.Closed)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<VaultAsset>> GetOpenVaultAssets(
        ChainKey chainKey,
        IReadOnlyCollection<string> storeIds,
        CancellationToken ct = default)
    {
        if (storeIds.Count == 0)
            return [];
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.VaultAssets.AsNoTracking()
            .Include(asset => asset.Vault).ThenInclude(vault => vault.Scope)
            .Where(asset => asset.Vault.Scope.ChainKey == chainKey &&
                            asset.Tier != VaultAssetTier.Closed &&
                            storeIds.Contains(asset.Vault.Scope.StoreId))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<VaultAsset>> GetDueLifecycleVaultAssets(
        ChainKey chainKey,
        DateTimeOffset checkAtOrBefore,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.VaultAssets.AsNoTracking()
            .Include(asset => asset.Vault).ThenInclude(vault => vault.Scope)
            .Where(asset => asset.Vault.Scope.ChainKey == chainKey &&
                            (asset.Tier == VaultAssetTier.Active || asset.Tier == VaultAssetTier.Grace) &&
                            (asset.NextLifecycleCheckAt == null ||
                             asset.NextLifecycleCheckAt <= checkAtOrBefore))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<VaultAsset>> GetVaultAssets(
        string storeId,
        string invoiceId,
        ChainKey chainKey,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.VaultAssets.AsNoTracking()
            .Include(asset => asset.Vault).ThenInclude(vault => vault.Scope)
            .Where(asset => asset.Vault.Scope.StoreId == storeId &&
                            asset.Vault.InvoiceId == invoiceId &&
                            asset.Vault.Scope.ChainKey == chainKey)
            .ToListAsync(ct);
    }

    public async Task Save(VaultAsset watch, CancellationToken ct = default)
    {
        await SaveMany([watch], ct);
    }

    public async Task SaveMany(IEnumerable<VaultAsset> watches, CancellationToken ct = default)
    {
        var batch = watches
            .DistinctBy(watch => (watch.VaultId, watch.Asset))
            .ToArray();
        if (batch.Length == 0)
            return;

        await using var db = await factory.CreateDbContextAsync(ct);
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            foreach (var watch in batch)
            {
                var updated = await db.VaultAssets
                    .Where(existing => existing.VaultId == watch.VaultId && existing.Asset == watch.Asset)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(existing => existing.LastObservedBalance, watch.LastObservedBalance)
                        .SetProperty(existing => existing.BalanceBlock, watch.BalanceBlock)
                        .SetProperty(existing => existing.PaymentCount, watch.PaymentCount)
                        .SetProperty(existing => existing.NextLifecycleCheckAt, watch.NextLifecycleCheckAt)
                        .SetProperty(existing => existing.Tier, watch.Tier)
                        .SetProperty(existing => existing.ClosedAt, watch.ClosedAt)
                        .SetProperty(existing => existing.CloseReason, watch.CloseReason), ct);
                if (updated == 0)
                    throw new DbUpdateConcurrencyException($"Vault asset {watch.VaultId}/{watch.Asset} was not found.");
            }

            await transaction.CommitAsync(ct);
        });
    }

    public async Task SaveReconciliationStateMany(IEnumerable<VaultAsset> watches, CancellationToken ct = default)
    {
        var batch = watches
            .DistinctBy(watch => (watch.VaultId, watch.Asset))
            .ToArray();
        if (batch.Length == 0)
            return;

        await using var db = await factory.CreateDbContextAsync(ct);
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            foreach (var watch in batch)
            {
                var updated = await db.VaultAssets
                    .Where(existing => existing.VaultId == watch.VaultId && existing.Asset == watch.Asset)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(existing => existing.LastObservedBalance, watch.LastObservedBalance)
                        .SetProperty(existing => existing.BalanceBlock, watch.BalanceBlock)
                        .SetProperty(existing => existing.PaymentCount, watch.PaymentCount), ct);
                if (updated == 0)
                    throw new DbUpdateConcurrencyException($"Vault asset {watch.VaultId}/{watch.Asset} was not found.");
            }

            await transaction.CommitAsync(ct);
        });
    }

    public async Task SaveLifecycle(VaultAsset watch, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var updated = await db.VaultAssets
            .Where(existing => existing.VaultId == watch.VaultId && existing.Asset == watch.Asset)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(existing => existing.NextLifecycleCheckAt, watch.NextLifecycleCheckAt)
                .SetProperty(existing => existing.Tier, watch.Tier)
                .SetProperty(existing => existing.ClosedAt, watch.ClosedAt)
                .SetProperty(existing => existing.CloseReason, watch.CloseReason), ct);
        if (updated == 0)
            throw new DbUpdateConcurrencyException($"Vault asset {watch.VaultId}/{watch.Asset} was not found.");
    }

    public async Task<long?> GetLastBlock(ChainKey chainKey, string rpcUrl, string networkId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.RpcCheckpoints.AsNoTracking()
            .Where(checkpoint => checkpoint.ChainKey == chainKey && checkpoint.RpcUrl == rpcUrl &&
                                 checkpoint.NetworkId == networkId)
            .Select(checkpoint => (long?)checkpoint.LastBlock)
            .FirstOrDefaultAsync(ct);
    }

    public async Task SaveLastBlock(
        ChainKey chainKey,
        string rpcUrl,
        string networkId,
        long lastBlock,
        CancellationToken ct = default) =>
        await UpsertLastBlock(chainKey, rpcUrl, networkId, lastBlock, allowRewind: false, ct);

    public async Task<IReadOnlyList<PendingScanTransfer>> GetPendingScanTransfers(
        ChainKey chainKey,
        string rpcUrl,
        string networkId,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.RpcScanTransfers.AsNoTracking()
            .Where(transfer => transfer.ChainKey == chainKey && transfer.RpcUrl == rpcUrl &&
                               transfer.NetworkId == networkId)
            .OrderBy(transfer => transfer.BlockNumber)
            .ThenBy(transfer => transfer.Address)
            .ThenBy(transfer => transfer.AssetKey)
            .ThenBy(transfer => transfer.TransferIndex)
            .Select(transfer => new PendingScanTransfer(
                transfer.BlockNumber,
                transfer.Address,
                transfer.AssetKey,
                transfer.TransactionHash,
                transfer.TransferIndex,
                transfer.Value))
            .ToListAsync(ct);
    }

    public async Task SaveScanProgress(
        ChainKey chainKey,
        string rpcUrl,
        string networkId,
        long lastBlock,
        IReadOnlyList<PendingScanTransfer> transfers,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var chain = chainKey.Value;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var records = transfers
                .Select(transfer => new RpcScanTransfer
                {
                    ChainKey = chainKey,
                    RpcUrl = rpcUrl,
                    NetworkId = networkId,
                    TransferKey = TransferKey(transfer),
                    BlockNumber = transfer.BlockNumber,
                    Address = transfer.Address,
                    AssetKey = transfer.AssetKey,
                    TransactionHash = transfer.TransactionHash,
                    TransferIndex = transfer.TransferIndex,
                    Value = transfer.Value
                })
                .DistinctBy(transfer => transfer.TransferKey)
                .ToArray();

            if (records.Length > 0)
            {
                var keys = records.Select(transfer => transfer.TransferKey).ToArray();
                var existingKeys = await db.RpcScanTransfers.AsNoTracking()
                    .Where(transfer => transfer.ChainKey == chainKey && transfer.RpcUrl == rpcUrl &&
                                       transfer.NetworkId == networkId && keys.Contains(transfer.TransferKey))
                    .Select(transfer => transfer.TransferKey)
                    .ToHashSetAsync(ct);
                db.RpcScanTransfers.AddRange(records.Where(transfer => !existingKeys.Contains(transfer.TransferKey)));
                await db.SaveChangesAsync(ct);
            }

            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO multichainpayments.rpc_checkpoint AS checkpoint (chain_key, rpc_url, network_id, last_block)
                VALUES ({chain}, {rpcUrl}, {networkId}, {lastBlock})
                ON CONFLICT (chain_key, rpc_url) DO UPDATE
                    SET last_block = CASE
                            WHEN checkpoint.network_id = EXCLUDED.network_id
                            THEN GREATEST(checkpoint.last_block, EXCLUDED.last_block)
                            ELSE EXCLUDED.last_block
                        END,
                        network_id = EXCLUDED.network_id
                """, ct);
            await DeleteTransfersForOtherNetworks(db, chain, rpcUrl, networkId, ct);
            await transaction.CommitAsync(ct);
        });
    }

    public async Task ClearPendingScanTransfers(
        ChainKey chainKey,
        string rpcUrl,
        string networkId,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var chain = chainKey.Value;
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM multichainpayments.rpc_scan_transfer
            WHERE chain_key = {chain} AND rpc_url = {rpcUrl} AND network_id = {networkId}
            """, ct);
    }

    public Task RewindLastBlock(
        ChainKey chainKey,
        string rpcUrl,
        string networkId,
        long lastBlock,
        CancellationToken ct = default) =>
        UpsertLastBlock(chainKey, rpcUrl, networkId, lastBlock, allowRewind: true, ct);

    private async Task UpsertLastBlock(
        ChainKey chainKey,
        string rpcUrl,
        string networkId,
        long lastBlock,
        bool allowRewind,
        CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var chain = chainKey.Value;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO multichainpayments.rpc_checkpoint AS checkpoint (chain_key, rpc_url, network_id, last_block)
                VALUES ({chain}, {rpcUrl}, {networkId}, {lastBlock})
                ON CONFLICT (chain_key, rpc_url) DO UPDATE
                    SET network_id = EXCLUDED.network_id,
                        last_block = CASE
                            WHEN checkpoint.network_id = EXCLUDED.network_id AND NOT {allowRewind}
                            THEN GREATEST(checkpoint.last_block, EXCLUDED.last_block)
                            ELSE EXCLUDED.last_block
                        END
                """, ct);
            await DeleteTransfersForOtherNetworks(db, chain, rpcUrl, networkId, ct);
            await transaction.CommitAsync(ct);
        });
    }

    private static async Task DeleteTransfersForOtherNetworks(
        MultiChainPaymentsDbContext db,
        string chain,
        string rpcUrl,
        string networkId,
        CancellationToken ct) =>
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM multichainpayments.rpc_scan_transfer
            WHERE chain_key = {chain} AND rpc_url = {rpcUrl} AND network_id <> {networkId}
            """, ct);

    private static string TransferKey(PendingScanTransfer transfer)
    {
        var payload = string.Join('\n',
            transfer.BlockNumber.ToString(CultureInfo.InvariantCulture),
            transfer.Address.ToLowerInvariant(),
            transfer.AssetKey.ToLowerInvariant(),
            transfer.TransactionHash?.ToLowerInvariant() ?? "",
            transfer.TransferIndex?.ToString(CultureInfo.InvariantCulture) ?? "",
            transfer.Value?.ToString(CultureInfo.InvariantCulture) ?? "");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    public async Task<bool> HasVaultAssetsForAsset(ChainKey chainKey, string asset, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.VaultAssets.AnyAsync(watch =>
            watch.Vault.Scope.ChainKey == chainKey && watch.Asset == asset, ct);
    }

    public async Task<int> DeleteClosedVaultAssetsBefore(
        ChainKey chainKey,
        DateTimeOffset closedBefore,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.VaultAssets
            .Where(asset => asset.Vault.Scope.ChainKey == chainKey &&
                            asset.Tier == VaultAssetTier.Closed &&
                            asset.LastObservedBalance == System.Numerics.BigInteger.Zero &&
                            asset.ClosedAt != null &&
                            asset.ClosedAt < closedBefore)
            .ExecuteDeleteAsync(ct);
    }

    public async Task<int> RetireDormantVaultAssets(
        ChainKey chainKey,
        DateTimeOffset dormantBefore,
        int maxDormantWatches,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var retired = await db.VaultAssets
            .Where(asset => asset.Vault.Scope.ChainKey == chainKey &&
                            asset.Tier == VaultAssetTier.Dormant &&
                            asset.ClosedAt <= dormantBefore)
            .ExecuteUpdateAsync(setters => setters.SetProperty(asset => asset.Tier, VaultAssetTier.Closed), ct);

        while (true)
        {
            var overflow = await db.VaultAssets
                .Include(asset => asset.Vault).ThenInclude(vault => vault.Scope)
                .Where(asset => asset.Vault.Scope.ChainKey == chainKey &&
                                asset.Tier == VaultAssetTier.Dormant)
                .OrderByDescending(asset => asset.ClosedAt)
                .ThenBy(asset => asset.VaultId)
                .ThenBy(asset => asset.Asset)
                .Skip(maxDormantWatches)
                .Take(1000)
                .ToListAsync(ct);
            if (overflow.Count == 0)
                break;

            foreach (var asset in overflow)
                asset.Tier = VaultAssetTier.Closed;
            await db.SaveChangesAsync(ct);
            retired += overflow.Count;
        }

        return retired;
    }
}
