// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public interface IAddressAllocator
{
    /// <summary>
    /// Returns the deposit address of the invoice, allocating one if needed. Idempotent per
    /// (store, invoice, chain): payment methods on the same chain consume exactly one reserved index.
    /// </summary>
    Task<Vault> GetOrAllocate(
        ChainStoreContext ctx,
        string invoiceId,
        IReadOnlyCollection<AssetId> assets,
        DateTimeOffset expiresAt,
        CancellationToken ct = default);

    Task<Vault> GetOrAllocate(
        ChainStoreContext ctx,
        string invoiceId,
        IReadOnlyCollection<AssetId> assets,
        DateTimeOffset expiresAt,
        DateTimeOffset lifecycleCheckAt,
        CancellationToken ct = default);
}

public sealed class AddressAllocator(
    IVaultStore allocations,
    IVaultAssetStore watches,
    ChainFamilyRegistry families,
    IIndexRecovery recovery,
    ChainOptionsRegistry chainOptions,
    TimeProvider timeProvider) : IAddressAllocator
{
    public async Task<Vault> GetOrAllocate(
        ChainStoreContext ctx,
        string invoiceId,
        IReadOnlyCollection<AssetId> assets,
        DateTimeOffset expiresAt,
        CancellationToken ct = default)
        => await GetOrAllocateCore(ctx, invoiceId, assets, expiresAt, null, ct);

    public Task<Vault> GetOrAllocate(
        ChainStoreContext ctx,
        string invoiceId,
        IReadOnlyCollection<AssetId> assets,
        DateTimeOffset expiresAt,
        DateTimeOffset lifecycleCheckAt,
        CancellationToken ct = default)
        => GetOrAllocateCore(ctx, invoiceId, assets, expiresAt, lifecycleCheckAt, ct);

    private async Task<Vault> GetOrAllocateCore(
        ChainStoreContext ctx,
        string invoiceId,
        IReadOnlyCollection<AssetId> assets,
        DateTimeOffset expiresAt,
        DateTimeOffset? lifecycleCheckAt,
        CancellationToken ct)
    {
        if (assets.Count == 0)
            throw new ArgumentException("At least one asset is required.", nameof(assets));

        if (recovery.IsRunning(ctx.StoreId, ctx.ChainKey))
            throw new PaymentMethodUnavailableException(
                $"{ctx.Chain.DisplayName} address index recovery is in progress.");

        var allocation = await Allocate(ctx, invoiceId, ct);
        if (allocation is null)
        {
            recovery.Trigger(ctx);
            throw new PaymentMethodUnavailableException(
                $"{ctx.Chain.DisplayName} address index is being recovered.");
        }

        await watches.EnsureVaultAssets(ctx.StoreId, invoiceId, allocation.ChainKey, allocation.Address, assets,
            expiresAt, lifecycleCheckAt, ct);
        return allocation;
    }

    private async Task<Vault?> Allocate(ChainStoreContext ctx, string invoiceId, CancellationToken ct)
    {
        try
        {
            var existing = await allocations.GetVault(ctx.StoreId, invoiceId, ctx.ChainKey, ct);
            if (existing is not null)
                return existing;

            var family = families.Get(ctx.Chain);
            var optionsForChain = chainOptions.Get(ctx.Chain);
            if (!optionsForChain.Deployment.TryValidate(family.Addresses, out var deploymentError))
                throw new PaymentMethodUnavailableException(deploymentError);
            var client = family.CreateClient(ctx.Chain, ctx.RpcUrl, ctx.RpcHeaders);
            HeadInfo head;
            using (RpcExecutionPolicy.LimitRetries(0, TimeSpan.FromSeconds(10)))
                head = await client.GetHead(ct);
            var checkpoint = await watches.GetLastBlock(
                ctx.ChainKey, ctx.RpcUrl.AbsoluteUri, ctx.Chain.NetworkId.ToString(CultureInfo.InvariantCulture), ct);
            var startBlock = Math.Max(head.Number, checkpoint ?? 0);

            return await allocations.GetOrCreateVault(
                       ctx.StoreId,
                       invoiceId,
                       ctx.ChainKey,
                       ctx.Wallet,
                       ctx.Factory,
                       index => new Vault
                       {
                           StoreId = ctx.StoreId,
                           InvoiceId = invoiceId,
                           ChainKey = ctx.ChainKey,
                           Wallet = ctx.Wallet,
                           Factory = ctx.Factory,
                           Idx = index,
                           StartBlock = startBlock,
                           Address = family.Vaults.PredictRange(
                               optionsForChain.Deployment, ctx.Wallet, index, 1)[0],
                           CreatedAt = timeProvider.GetUtcNow()
                       },
                       ct);
        }
        catch (ChainRpcException e)
        {
            throw new PaymentMethodUnavailableException($"{ctx.Chain.DisplayName} RPC is unavailable ({e.Message})", e);
        }
    }

}
