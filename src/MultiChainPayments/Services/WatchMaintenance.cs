// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public sealed class WatchMaintenance(
    IVaultAssetStore watches,
    IVaultStore allocations,
    IInvoiceGateway invoices,
    ChainRegistry chains,
    ChainFamilyRegistry families,
    IAssetCatalog assets,
    MultiChainPaymentsOptions options,
    TimeProvider timeProvider,
    ILogger<WatchMaintenance> logger)
{
    public async Task SweepLifecycle(CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        foreach (var chain in chains.Chains)
        {
            var due = await watches.GetDueLifecycleVaultAssets(chain.Key, now, ct);
            if (due.Count > 0)
            {
                var snapshots = await invoices.Load(due.Select(w => w.InvoiceId).Distinct().ToList(), ct);
                foreach (var watch in due)
                {
                    snapshots.TryGetValue(watch.InvoiceId, out var invoice);
                    var payments = invoice?.PaymentsOf(watch.Address, watch.Asset).ToList() ?? [];
                    if (assets.Find(watch.ChainKey,
                            AssetId.FromKey(watch.Asset, families.Get(chain).Addresses)) is null)
                    {
                        logger.LogInformation(
                            "Closing watch {WatchId} because asset {Asset} on chain {ChainKey} is no longer in the asset catalog",
                            $"{watch.StoreId}/{watch.InvoiceId}/{watch.Asset}", watch.Asset, watch.ChainKey);
                        WatchLifecycle.Close(watch, CloseReason.AssetRemoved, now);
                    }
                    else
                    {
                        var decision = WatchLifecycle.Evaluate(invoice, payments, now, options.MaxGracePeriod);
                        watch.Tier = decision.Tier;
                        if (decision.IsClosed)
                            WatchLifecycle.Close(watch, decision.Reason, now);

                        watch.NextLifecycleCheckAt = invoice is null || payments.Any(NeedsPromptReconciliation)
                            ? null
                            : WatchLifecycle.NextLifecycleCheckAt(invoice, now, options.MaxGracePeriod);
                    }

                    await watches.SaveLifecycle(watch, ct);
                }
            }

            var retired = await watches.RetireDormantVaultAssets(
                chain.Key, now.AddDays(-options.DormantWatchTtlDays), options.MaxDormantWatches, ct);
            if (retired > 0)
                logger.LogInformation("Retired {Count} dormant {Chain} watches by TTL or cap", retired, chain.DisplayName);
        }
    }

    private static bool NeedsPromptReconciliation(PaymentView payment) =>
        payment.Status == PaymentStatus.Processing ||
        payment.Status != PaymentStatus.Unaccounted &&
        payment.Data.TxHash is null &&
        !payment.Data.TxLookupDone;

    public async Task PruneClosedWatches(CancellationToken ct)
    {
        var closedBefore = timeProvider.GetUtcNow().AddDays(-options.ClosedWatchRetentionDays);
        foreach (var chain in chains.Chains)
        {
            var deleted = await watches.DeleteClosedVaultAssetsBefore(chain.Key, closedBefore, ct);
            if (deleted > 0)
                logger.LogInformation("Deleted {Count} {Chain} watches closed before {ClosedBefore}",
                    deleted, chain.DisplayName, closedBefore);
        }
    }

    public async Task Bootstrap(CancellationToken ct)
    {
        var monitored = await invoices.GetMonitoredInvoices(options.BootstrapLookback, ct);
        if (monitored.Count == 0)
            return;

        var invoiceIds = monitored.Select(item => item.InvoiceId).Distinct(StringComparer.Ordinal).ToArray();
        var invoiceSnapshots = await invoices.Load(invoiceIds, ct);
        var allocationsByInvoice = (await allocations.GetBootstrapVaults(
                monitored.Select(item => item.StoreId).Distinct(StringComparer.Ordinal).ToArray(),
                invoiceIds,
                ct))
            .ToDictionary(
                allocation => (allocation.StoreId, allocation.InvoiceId, allocation.ChainKey));
        var created = 0;
        var now = timeProvider.GetUtcNow();
        foreach (var (storeId, invoiceId) in monitored)
        {
            if (!invoiceSnapshots.TryGetValue(invoiceId, out var invoice))
                continue;

            foreach (var group in invoice.MultiChainPaymentsAssets.GroupBy(asset => asset.ChainKey))
            {
                if (!allocationsByInvoice.TryGetValue((storeId, invoiceId, group.Key), out var allocation))
                    continue;

                var assets = group.Select(asset => asset.Asset).Distinct().ToList();
                var existing = allocation.Assets.ToHashSet(StringComparer.Ordinal);
                var missing = assets.Where(asset => !existing.Contains(asset.Key)).ToList();
                if (missing.Count == 0)
                    continue;

                var expiresAt = WatchLifecycle.TrackingExpiresAt(invoice.InvoiceTime, invoice.ExpirationTime, now);
                var lifecycleCheckAt = WatchLifecycle.NextLifecycleCheckAt(invoice, now, options.MaxGracePeriod);
                await watches.EnsureVaultAssets(storeId, invoiceId, allocation.ChainKey, allocation.Address, assets,
                    expiresAt, lifecycleCheckAt, ct);
                created += missing.Count;
            }
        }

        if (created > 0)
            logger.LogInformation("Rebuilt {Count} MultiChainPayments watches from monitored invoice prompts", created);
    }
}
