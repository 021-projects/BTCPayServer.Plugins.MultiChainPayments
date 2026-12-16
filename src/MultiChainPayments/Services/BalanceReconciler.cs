// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using BTCPayServer.Data;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

/// <summary>A watch and its invoice snapshot when reconciliation has determined that one is needed.</summary>
public sealed record WatchWork(
    VaultAsset VaultAsset,
    InvoiceSnapshot? Invoice,
    IReadOnlyList<IncomingTransfer>? IncomingTransfers = null);

/// <summary>Reconciles native assets and fungible-token watches against the chain.</summary>
public interface IBalanceReconciler
{
    /// <summary>
    /// Reads the balances at <paramref name="head"/> for every work item, credits and settles payments, updates the
    /// tier and persists each watch. A failure on one item never affects the others; RPC failures leave the
    /// watch untouched so the next cycle retries.
    /// </summary>
    Task<long?> Reconcile(
        IChainClient client,
        HeadInfo head,
        IReadOnlyList<WatchWork> work,
        DateTimeOffset now,
        CancellationToken ct = default,
        long? minimumPosition = null);
}

public sealed class BalanceReconciler(
    IVaultAssetStore watches,
    IInvoiceGateway invoices,
    ChainRegistry chains,
    ChainFamilyRegistry families,
    ChainOptionsRegistry chainOptions,
    IAssetCatalog assets,
    ChainWatchStatus status,
    ILogger<BalanceReconciler> logger) : IBalanceReconciler
{
    private const long MaxObservationSkewBlocks = 32;

    private readonly record struct WatchSnapshot(
        BigInteger Balance,
        long BalanceBlock,
        int PaymentCount)
    {
        public static WatchSnapshot Capture(VaultAsset watch) => new(
            watch.LastObservedBalance,
            watch.BalanceBlock,
            watch.PaymentCount);
    }

    private sealed class PaymentState(PaymentView view)
    {
        public string Id { get; } = view.Id;
        public PaymentStatus Status { get; set; } = view.Status;
        public VaultPaymentData Data { get; } = view.Data;
        public bool Dirty { get; set; }
    }

    private sealed class CycleCache(IChainClient client, HeadInfo head, HeadInfo canonicalHead)
    {
        private readonly Dictionary<long, string?> _hashes = new();
        public async Task PrefillHashes(IEnumerable<long> numbers, CancellationToken ct)
        {
            var requested = numbers.Distinct().ToList();
            foreach (var number in requested.Where(n => n > canonicalHead.Number))
                _hashes[number] = null;
            var missing = requested
                .Where(n => n != head.Number && n != canonicalHead.Number &&
                            n <= canonicalHead.Number && !_hashes.ContainsKey(n))
                .ToList();
            if (missing.Count == 0)
                return;
            var blocks = await client.GetBlockHashes(missing, ct);
            for (var i = 0; i < missing.Count; i++)
                _hashes[missing[i]] = blocks.GetValueOrDefault(missing[i]);
        }

        public async Task<string?> HashAt(long number, CancellationToken ct)
        {
            if (number == head.Number)
                return head.Hash;
            if (number == canonicalHead.Number)
                return canonicalHead.Hash;
            if (number > canonicalHead.Number)
                return _hashes[number] = null;
            if (_hashes.TryGetValue(number, out var h))
                return h;
            var blocks = await client.GetBlockHashes([number], ct);
            return _hashes[number] = blocks.GetValueOrDefault(number);
        }

    }

    private sealed record ReconcileItem(
        WatchWork Work,
        AssetId Asset,
        AssetDescriptor Descriptor,
        BalanceResult Balance,
        long Position);

    private sealed record ReconcileContext(
        IChainClient Client,
        HeadInfo Head,
        HeadInfo CanonicalHead,
        CycleCache Cache,
        ChainOptions ChainTiming,
        IDictionary<(long VaultId, string Asset), VaultAsset> DirtyWatches,
        IInvoiceWriteSession InvoiceSession,
        DateTimeOffset Now)
    {
        public Dictionary<string, string?> ProcessingHashes { get; } = new(StringComparer.Ordinal);
        public ChainFinality Finality => Client.Capabilities.Finality;
    }

    private sealed record DepositAttempt(
        VaultAsset Watch,
        AssetId Asset,
        AssetDescriptor Descriptor,
        List<PaymentState> Payments,
        BigInteger Last,
        BigInteger Balance,
        IReadOnlyList<IncomingTransfer> ObservedTransfers);

    public async Task<long?> Reconcile(
        IChainClient client,
        HeadInfo head,
        IReadOnlyList<WatchWork> work,
        DateTimeOffset now,
        CancellationToken ct = default,
        long? minimumPosition = null)
    {
        if (work.Count == 0)
            return null;

        var supported = new List<(WatchWork Work, AssetId Asset, AssetDescriptor Descriptor)>(work.Count);
        var dirtyWatches = new Dictionary<(long VaultId, string Asset), VaultAsset>();
        foreach (var item in work)
        {
            var chain = chains.Get(item.VaultAsset.ChainKey);
            var asset = AssetId.FromKey(item.VaultAsset.Asset, families.Get(chain).Addresses);
            var descriptor = assets.Find(item.VaultAsset.ChainKey, asset);
            if (descriptor is null)
            {
                continue;
            }

            supported.Add((item, asset, descriptor));
        }
        if (dirtyWatches.Count > 0)
            await watches.SaveReconciliationStateMany(dirtyWatches.Values, ct);
        if (supported.Count == 0)
            return null;

        var observation = await client.ObserveBalances(
            supported.Select(item => new BalanceRequest(item.Work.VaultAsset.Address, item.Asset)).ToList(), ct);
        if (observation.Balances.Count != supported.Count)
            throw new ChainRpcException("RPC returned an incomplete balance observation.");

        var highestPosition = observation.Balances.Max(item => item.Position);
        var lowestPosition = observation.Balances.Min(item => item.Position);
        var positionSkew = highestPosition - lowestPosition;
        if (positionSkew > MaxObservationSkewBlocks)
        {
            logger.LogWarning(
                "Deferring balance reconciliation because observation positions are inconsistent: lowest {LowestPosition}, highest {HighestPosition}, skew {PositionSkew} blocks, supplied head {HeadBlock}, watch count {WatchCount}",
                lowestPosition,
                highestPosition,
                positionSkew,
                head.Number,
                observation.Balances.Count);
            throw new ChainRpcException(
                $"RPC returned balance observations {positionSkew} blocks apart.",
                transient: true);
        }

        if (BlockDistance(lowestPosition, head.Number) > MaxObservationSkewBlocks ||
            BlockDistance(highestPosition, head.Number) > MaxObservationSkewBlocks)
        {
            var suppliedHead = head;
            head = await client.GetHead(ct);
            logger.LogInformation(
                "Refreshed chain head after balance observations: supplied head {SuppliedHead}, refreshed head {RefreshedHead}, observed range [{LowestPosition}, {HighestPosition}]",
                suppliedHead.Number,
                head.Number,
                lowestPosition,
                highestPosition);

            var refreshedSkew = Math.Max(
                BlockDistance(lowestPosition, head.Number),
                BlockDistance(highestPosition, head.Number));
            if (refreshedSkew > MaxObservationSkewBlocks)
            {
                logger.LogWarning(
                    "Deferring balance reconciliation because observations do not match refreshed head: refreshed head {RefreshedHead}, observed range [{LowestPosition}, {HighestPosition}], maximum skew {PositionSkew} blocks",
                    head.Number,
                    lowestPosition,
                    highestPosition,
                    refreshedSkew);
                throw new ChainRpcException(
                    $"RPC balance observations do not match refreshed head {head.Number}.",
                    transient: true);
            }
        }

        if (minimumPosition is { } previousPosition &&
            observation.Balances.Any(item => item.Position < previousPosition))
            throw new ChainRpcException(
                $"RPC returned a regressing chain position ({observation.Balances.Min(item => item.Position)} < {previousPosition}).",
                transient: true);

        var invoiceIds = supported
            .Select(item => item.Work.VaultAsset.InvoiceId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        await using var invoiceSession = await invoices.LoadForWrites(invoiceIds, ct);
        var items = supported.Select((item, index) => new ReconcileItem(
                item.Work with
                {
                    Invoice = invoiceSession.Snapshots.GetValueOrDefault(item.Work.VaultAsset.InvoiceId)
                },
                item.Asset,
                item.Descriptor,
                observation.Balances[index].Balance,
                observation.Balances[index].Position))
            .ToList();
        var groups = items.GroupBy(item => item.Position)
            .OrderBy(group => group.Key);
        foreach (var group in groups)
        {
            var number = group.Key;
            string hash;
            if (number == head.Number)
                hash = head.Hash;
            else
            {
                var hashes = await client.GetBlockHashes([number], ct);
                if (!hashes.TryGetValue(number, out hash))
                    throw new ChainRpcException($"RPC omitted block {number} from its hash batch.");
            }

            var groupHead = new HeadInfo(number, hash);
            var groupWork = group.ToList();
            var chainTiming = chainOptions.Get(chains.Get(groupWork[0].Work.VaultAsset.ChainKey));
            var context = new ReconcileContext(
                client, groupHead, head, new CycleCache(client, groupHead, head), chainTiming, dirtyWatches,
                invoiceSession, now);
            await ReconcileGroup(context, groupWork, ct);
        }

        if (dirtyWatches.Count > 0)
            await watches.SaveReconciliationStateMany(dirtyWatches.Values, ct);
        return highestPosition;
    }

    private static long BlockDistance(long left, long right) =>
        left >= right ? left - right : right - left;

    private async Task ReconcileGroup(
        ReconcileContext context,
        List<ReconcileItem> supported,
        CancellationToken ct)
    {
        var processingPayments = supported
            .Where(item => item.Balance.Success)
            .SelectMany(item =>
            item.Work.Invoice?.PaymentsOf(item.Work.VaultAsset.Address, item.Work.VaultAsset.Asset)
                .Where(p => p.Status == PaymentStatus.Processing)
                ?? [])
            .ToList();
        var processingBlocks = processingPayments.Select(payment => payment.Data.SeenBlock).ToList();
        var hashesPrefilled = context.Finality is Final;
        try
        {
            if (context.Finality is not Final)
            {
                await context.Cache.PrefillHashes(processingBlocks, ct);
                hashesPrefilled = true;
            }
        }
        catch (ChainRpcException ex)
        {
            hashesPrefilled = false;
            logger.LogWarning("Could not prefetch {Count} block hashes: {Message}", processingBlocks.Count, ex.Message);
        }

        if (hashesPrefilled)
            foreach (var payment in processingPayments)
                context.ProcessingHashes[payment.Id] = await context.Cache.HashAt(payment.Data.SeenBlock, ct);

        for (var i = 0; i < supported.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = supported[i];
            var watch = item.Work.VaultAsset;
            if (!item.Balance.Success)
            {
                var errorData = item.Balance.ErrorData ?? "unavailable";
                logger.LogWarning(
                    "Balance read failed; it will be retried. Store {StoreId}, chain {ChainKey}, watch {WatchId}, vault index {VaultIndex}, method eth_call, address {Address}, asset {Asset}, request block tag latest, observed block {ObservationBlock}, head block {HeadBlock}, error data {ErrorData}",
                    watch.StoreId,
                    watch.ChainKey.Value,
                    WatchLabel(watch),
                    watch.Vault.Idx,
                    watch.Address,
                    item.Asset.Key,
                    item.Position,
                    context.Head.Number,
                    errorData);
                continue;
            }
            try
            {
                await ReconcileOne(context, item, ct);
            }
            catch (ChainRpcException ex)
            {
                logger.LogWarning("RPC error while reconciling watch {WatchId}: {Message}", WatchLabel(watch), ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Failed to reconcile watch {WatchId}", WatchLabel(watch));
            }
        }
    }

    private async Task ReconcileOne(
        ReconcileContext context,
        ReconcileItem item,
        CancellationToken ct)
    {
        var w = item.Work.VaultAsset;
        var invoice = item.Work.Invoice;
        var asset = item.Asset;
        var head = context.Head;
        var balance = item.Balance.Value;
        var original = WatchSnapshot.Capture(w);

        if (invoice is null)
        {
            w.LastObservedBalance = balance;
            w.BalanceBlock = head.Number;
            MarkDirtyIfChanged(w, original, context.DirtyWatches);
            return;
        }

        var payments = invoice.PaymentsOf(w.Address, w.Asset).OrderBy(p => p.Data.Ordinal)
            .Select(p => new PaymentState(p)).ToList();
        var paymentAfterObservation = payments.FirstOrDefault(payment =>
            payment.Status == PaymentStatus.Processing &&
            payment.Data.LastBalanceBlock >= head.Number);
        if (paymentAfterObservation is not null)
        {
            logger.LogWarning(
                "Deferring reconciliation for watch {WatchId}: observation block {ObservationBlock} is not after payment {PaymentId} last balance block {LastBalanceBlock} (payment seen block {SeenBlock}); observed balance {ObservedBalance}, payment balance after {BalanceAfter}",
                WatchLabel(w),
                head.Number,
                paymentAfterObservation.Id,
                paymentAfterObservation.Data.LastBalanceBlock,
                paymentAfterObservation.Data.SeenBlock,
                balance,
                paymentAfterObservation.Data.BalanceAfterUnits);
            return;
        }

        var fresh = w.BalanceBlock == 0 && w.PaymentCount == 0 && payments.Count == 0;
        BigInteger last;
        if (fresh)
        {
            last = BigInteger.Zero;
            w.BalanceBlock = Math.Min(w.StartBlock, head.Number);
        }
        else
        {
            var storedLast = w.LastObservedBalance;
            var storedPaymentCount = w.PaymentCount;
            last = RepairFromInvoice(w, payments);
            if (last != storedLast || w.PaymentCount != storedPaymentCount)
            {
                var latest = payments.LastOrDefault();
                logger.LogInformation(
                    "Repaired reconciliation baseline for watch {WatchId}: stored balance {StoredBalance}, repaired balance {RepairedBalance}, stored payment count {StoredPaymentCount}, invoice payment count {InvoicePaymentCount}, latest payment {PaymentId} status {PaymentStatus}, tx hash {TransactionHash}, tx lookup done {TxLookupDone}, previous balance {PreviousBalance}, balance after {BalanceAfter}, observed balance {ObservedBalance}, observation block {ObservationBlock}, head block {HeadBlock}",
                    WatchLabel(w),
                    storedLast,
                    last,
                    storedPaymentCount,
                    payments.Count,
                    latest?.Id,
                    latest?.Status,
                    latest?.Data.TxHash,
                    latest?.Data.TxLookupDone,
                    latest?.Data.PreviousBalanceUnits,
                    latest?.Data.BalanceAfterUnits,
                    balance,
                    item.Position,
                    head.Number);
            }
        }

        if (context.Finality is not Final)
        {
            var reorgs = await ApplyReorgs(context, w, asset, payments, balance, last, ct);
            if (reorgs.Retry)
                return;
            last = reorgs.Last;
        }
        SettleConfirmed(payments, context.ProcessingHashes, head, invoice.RequiredConfirmations, context.Finality);

        var (updatedLast, abort) = await CreditDeposit(context, new DepositAttempt(
            w, asset, item.Descriptor, payments, last, balance, item.Work.IncomingTransfers ?? []), ct);
        last = updatedLast;

        if (abort)
        {
            w.LastObservedBalance = balance;
            w.BalanceBlock = head.Number;
            await FlushDirty(context.InvoiceSession, w.InvoiceId, payments, ct);
            MarkDirtyIfChanged(w, original, context.DirtyWatches);
            return;
        }

        w.LastObservedBalance = balance;
        w.BalanceBlock = head.Number;

        await ResolveTransactionHashes(context.Client, w, asset, payments, ct);
        await FlushDirty(context.InvoiceSession, w.InvoiceId, payments, ct);

        MarkDirtyIfChanged(w, original, context.DirtyWatches);
    }

    private static void MarkDirtyIfChanged(
        VaultAsset watch,
        WatchSnapshot original,
        IDictionary<(long VaultId, string Asset), VaultAsset> dirtyWatches)
    {
        if (original != WatchSnapshot.Capture(watch))
            dirtyWatches[(watch.VaultId, watch.Asset)] = watch;
    }

    private static BigInteger RepairFromInvoice(
        VaultAsset watch,
        List<PaymentState> payments)
    {
        var last = watch.LastObservedBalance;

        if (payments.Count > 0)
        {
            var latest = payments[^1];
            if (payments.Count > watch.PaymentCount)
            {
                last = latest.Status == PaymentStatus.Unaccounted ? latest.Data.PreviousBalanceUnits : latest.Data.BalanceAfterUnits;
                watch.PaymentCount = payments.Count;
            }
            else if (latest.Status == PaymentStatus.Unaccounted && last > latest.Data.PreviousBalanceUnits)
            {
                last = latest.Data.PreviousBalanceUnits;
            }
            else if (latest.Status != PaymentStatus.Unaccounted && last > latest.Data.BalanceAfterUnits)
            {
                last = latest.Data.BalanceAfterUnits;
            }
        }
        return last;
    }

    private async Task<(BigInteger Last, bool Retry)> ApplyReorgs(
        ReconcileContext context,
        VaultAsset watch,
        AssetId asset,
        List<PaymentState> payments,
        BigInteger balance,
        BigInteger last,
        CancellationToken ct)
    {
        foreach (var p in payments.Where(p => p.Status == PaymentStatus.Processing))
        {
            var aboveHead = p.Data.SeenBlock > context.CanonicalHead.Number;
            var hasCanonicalHash = context.ProcessingHashes.TryGetValue(p.Id, out var canonicalHash);
            if (!aboveHead &&
                (!hasCanonicalHash || canonicalHash is null ||
                 string.Equals(canonicalHash, p.Data.SeenBlockHash, StringComparison.OrdinalIgnoreCase)))
            {
                if (!aboveHead && (!hasCanonicalHash || canonicalHash is null))
                    logger.LogWarning(
                        "Skipping reorg validation for payment {PaymentId}, watch {WatchId}: canonical hash unavailable for seen block {SeenBlock}, stored block hash {StoredBlockHash}, payment hash entry present {HashEntryPresent}, observed balance {ObservedBalance}, payment balance after {BalanceAfter}",
                        p.Id,
                        WatchLabel(watch),
                        p.Data.SeenBlock,
                        p.Data.SeenBlockHash,
                        hasCanonicalHash,
                        balance,
                        p.Data.BalanceAfterUnits);
                continue;
            }

            logger.LogWarning(
                "Reorg validation triggered for payment {PaymentId}, watch {WatchId}: seen block {SeenBlock}, stored block hash {StoredBlockHash}, canonical block {CanonicalBlock}, canonical block hash {CanonicalBlockHash}, above canonical head {AboveCanonicalHead}, observed balance {ObservedBalance} at block {ObservationBlock} hash {ObservationBlockHash}, payment balance after {BalanceAfter}, previous balance {PreviousBalance}, tx hash {TransactionHash}",
                p.Id,
                WatchLabel(watch),
                p.Data.SeenBlock,
                p.Data.SeenBlockHash,
                context.CanonicalHead.Number,
                canonicalHash,
                aboveHead,
                balance,
                context.Head.Number,
                context.Head.Hash,
                p.Data.BalanceAfterUnits,
                p.Data.PreviousBalanceUnits,
                p.Data.TxHash);

            // A lower balance alone is not proof of a reorg (stale node, sibling block, sweep): check the transaction itself.
            var baselineBeforeValidation = last;
            bool? stillCanonical = balance >= p.Data.BalanceAfterUnits;
            if (stillCanonical is false)
                stillCanonical = await IsTransactionCanonical(context, watch, asset, p, balance, ct);
            else if (stillCanonical is true)
                logger.LogInformation(
                    "Retaining payment {PaymentId} during reorg validation because observed balance {ObservedBalance} is at least its recorded balance {BalanceAfter}",
                    p.Id,
                    balance,
                    p.Data.BalanceAfterUnits);

            if (stillCanonical is null)
            {
                logger.LogWarning(
                    "Could not determine whether payment {PaymentId} is canonical; deferring reconciliation with status {PaymentStatus} unchanged",
                    p.Id,
                    p.Status);
                return (last, true);
            }

            if (stillCanonical.Value)
            {
                p.Data.SeenBlock = context.Head.Number;
                p.Data.SeenBlockHash = context.Head.Hash;
                p.Dirty = true;
                logger.LogInformation(
                    "Reorg detected for payment {PaymentId}, re-tagged to block {Block}", p.Id, context.Head.Number);
            }
            else
            {
                p.Status = PaymentStatus.Unaccounted;
                p.Dirty = true;
                if (p.Data.PreviousBalanceUnits < last)
                    last = p.Data.PreviousBalanceUnits;
                logger.LogWarning(
                    "Payment {PaymentId} was marked Unaccounted after reorg validation: watch {WatchId}, tx hash {TransactionHash}, seen block {SeenBlock}, stored block hash {StoredBlockHash}, canonical block hash {CanonicalBlockHash}, observed balance {ObservedBalance}, payment balance after {BalanceAfter}, previous balance {PreviousBalance}, baseline before invalidation {BaselineBefore}, resulting baseline {ResultingBaseline}",
                    p.Id,
                    WatchLabel(watch),
                    p.Data.TxHash,
                    p.Data.SeenBlock,
                    p.Data.SeenBlockHash,
                    canonicalHash,
                    balance,
                    p.Data.BalanceAfterUnits,
                    p.Data.PreviousBalanceUnits,
                    baselineBeforeValidation,
                    last);
            }
        }
        return (last, false);
    }

    /// <summary>Returns null when the chain lookup fails, so the caller retries instead of invalidating.</summary>
    private async Task<bool?> IsTransactionCanonical(
        ReconcileContext context,
        VaultAsset watch,
        AssetId asset,
        PaymentState payment,
        BigInteger observedBalance,
        CancellationToken ct)
    {
        if (payment.Data.LastBalanceBlock >= context.Head.Number)
        {
            logger.LogWarning(
                "Cannot verify payment {PaymentId} during reorg validation: lookup range ({LastBalanceBlock}, {HeadBlock}] is empty; deferring reconciliation",
                payment.Id,
                payment.Data.LastBalanceBlock,
                context.Head.Number);
            return null;
        }

        if (payment.Data.TxHash is not { Length: > 0 } hash)
        {
            logger.LogWarning(
                "Cannot verify payment {PaymentId} during reorg validation because it has no transaction hash; watch {WatchId}, balance range ({LastBalanceBlock}, {HeadBlock}], observed balance {ObservedBalance}, payment balance after {BalanceAfter}",
                payment.Id,
                WatchLabel(watch),
                payment.Data.LastBalanceBlock,
                context.Head.Number,
                observedBalance,
                payment.Data.BalanceAfterUnits);
            return false;
        }
        try
        {
            var transfers = await context.Client.ResolveIncomingTransfers(
                watch.Address, asset, payment.Data.LastBalanceBlock, context.Head.Number, ct);
            var found = transfers.Any(transfer =>
                string.Equals(transfer.TransactionHash, hash, StringComparison.OrdinalIgnoreCase));
            logger.LogInformation(
                "Reorg transaction lookup for payment {PaymentId}, watch {WatchId}: tx hash {TransactionHash}, scanned range ({LastBalanceBlock}, {HeadBlock}], returned transfers {TransferCount}, transaction found {TransactionFound}, returned hashes {ReturnedHashes}",
                payment.Id,
                WatchLabel(watch),
                hash,
                payment.Data.LastBalanceBlock,
                context.Head.Number,
                transfers.Count,
                found,
                string.Join(",", transfers.Take(10).Select(transfer => transfer.TransactionHash)));
            return found;
        }
        catch (ChainRpcException ex)
        {
            logger.LogWarning(
                ex,
                "Reorg transaction lookup failed for payment {PaymentId}, watch {WatchId}: tx hash {TransactionHash}, scanned range ({LastBalanceBlock}, {HeadBlock}], transient {Transient}",
                payment.Id,
                WatchLabel(watch),
                hash,
                payment.Data.LastBalanceBlock,
                context.Head.Number,
                ex.Transient);
            return null;
        }
    }

    private static void SettleConfirmed(
        IEnumerable<PaymentState> payments,
        IReadOnlyDictionary<string, string?> processingHashes,
        HeadInfo head,
        int requiredConfirmations,
        ChainFinality finality)
    {
        foreach (var payment in payments.Where(payment => payment.Status == PaymentStatus.Processing))
        {
            var final = finality is Final ||
                        processingHashes.TryGetValue(payment.Id, out var hash) &&
                        string.Equals(hash, payment.Data.SeenBlockHash, StringComparison.OrdinalIgnoreCase) &&
                        WatchLifecycle.HasEnoughConfirmations(
                            payment.Data.SeenBlock, head.Number, requiredConfirmations);
            if (final)
            {
                payment.Status = PaymentStatus.Settled;
                payment.Dirty = true;
            }
        }
    }

    private async Task<(BigInteger Last, bool Abort)> CreditDeposit(
        ReconcileContext context,
        DepositAttempt attempt,
        CancellationToken ct)
    {
        var watch = attempt.Watch;
        var asset = attempt.Asset;
        var descriptor = attempt.Descriptor;
        var payments = attempt.Payments;
        var last = attempt.Last;
        var balance = attempt.Balance;
        var observedTransfers = attempt.ObservedTransfers;
        if (balance > last)
        {
            var diff = balance - last;
            var realDivisibility = descriptor.Decimals;
            if (!BaseUnitConverter.TryToDecimal(diff, realDivisibility, out _))
            {
                logger.LogError("Deposit of {Units} base units to watch {WatchId} cannot be represented exactly and was not credited", diff, WatchLabel(watch));
            }
            else
            {
                var evidence = observedTransfers
                    .Where(transfer => transfer.BlockNumber > watch.BalanceBlock &&
                                       transfer.BlockNumber <= context.Head.Number)
                    .Where(transfer => !string.IsNullOrWhiteSpace(transfer.TransactionHash) &&
                                       transfer.Value is { } value && value > BigInteger.Zero)
                    .Select(transfer => new PaymentEvidence(
                        transfer.TransactionHash!,
                        transfer.Value!.Value,
                        transfer.TransferIndex))
                    .ToList();
                if (context.Client.Capabilities.NativeDiscovery == NativeDepositDiscovery.BalanceHistory && asset.IsNative)
                {
                    var resolvedTransfers = await context.Client.LocateIncomingTransfers(
                        watch.Address, asset, watch.BalanceBlock, context.Head.Number, last, ct);
                    evidence = resolvedTransfers
                        .Where(transfer => !string.IsNullOrWhiteSpace(transfer.TransactionHash) &&
                                           transfer.Value > BigInteger.Zero)
                        .Select(transfer => new PaymentEvidence(
                            transfer.TransactionHash, transfer.Value, transfer.TransferIndex))
                        .ToList();
                }
                var liveHashes = payments
                    .Where(payment => payment.Status != PaymentStatus.Unaccounted)
                    .Select(payment => payment.Data.TxHash)
                    .Where(hash => hash is not null)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (evidence.Count > 0 && evidence.All(item => liveHashes.Contains(item.TransactionHash)))
                {
                    // Already credited by a live payment (e.g. re-seen after a false reorg): don't credit it twice.
                    return (balance, false);
                }
                var effects = PaymentLedger.Apply(
                    new PaymentLedgerState(last), balance, evidence);
                if (effects.UnattributedResidual > BigInteger.Zero)
                {
                    status.IncrementUnattributedResiduals(watch.ChainKey);
                    logger.LogWarning(
                        "Unattributed residual of {Units} base units for watch {WatchId}: observed balance {ObservedBalance}, reconciliation baseline {Baseline}, total balance delta {BalanceDelta}, stored last observed balance {StoredBalance}, balance block {BalanceBlock}, observation head {ObservationHead} hash {ObservationHeadHash}, new payment count {PaymentCount}, evidence transfer count {EvidenceTransferCount}, evidence amounts {EvidenceAmounts}, evidence hashes {EvidenceHashes}",
                        effects.UnattributedResidual,
                        WatchLabel(watch),
                        balance,
                        last,
                        diff,
                        watch.LastObservedBalance,
                        watch.BalanceBlock,
                        context.Head.Number,
                        context.Head.Hash,
                        effects.Payments.Count,
                        evidence.Count,
                        string.Join(",", evidence.Select(item => item.Amount)),
                        string.Join(",", evidence.Take(10).Select(item => item.TransactionHash)));
                }
                if (effects.EvidenceExceedsBalanceDelta)
                    logger.LogWarning(
                        "Transfer evidence exceeded the observed balance delta for watch {WatchId}; crediting only the unattributed balance delta",
                        WatchLabel(watch));

                await FlushDirty(context.InvoiceSession, watch.InvoiceId, payments, ct);
                var ordinal = watch.PaymentCount;
                foreach (var payment in effects.Payments)
                {
                    var chain = chains.Get(watch.ChainKey);
                    var data = BuildPaymentData(
                        watch,
                        chain.NetworkId,
                        descriptor,
                        payment,
                        ordinal,
                        watch.BalanceBlock,
                        context.Head);
                    var id = PaymentIds.Create(asset, chain.NetworkId, watch.Address, ordinal);
                    if (!await context.InvoiceSession.AddPayment(
                            watch.InvoiceId, id, PaymentStatus.Processing, context.Now, data, ct))
                    {
                        logger.LogWarning("A ledger effect could not be applied for watch {WatchId}", WatchLabel(watch));
                        return (last, true);
                    }

                    payments.Add(new PaymentState(new PaymentView(id, PaymentStatus.Processing, data)));
                    ordinal++;
                }

                watch.PaymentCount = ordinal;
                last = effects.Balance;
            }
        }
        else if (balance < last)
        {
            // Sweep by the merchant (or an accounted reorg above): payments stay untouched.
            last = balance;
        }

        return (last, false);
    }

    private async Task ResolveTransactionHashes(
        IChainClient client,
        VaultAsset watch,
        AssetId asset,
        IEnumerable<PaymentState> payments,
        CancellationToken ct)
    {
        foreach (var payment in payments.Where(payment =>
                     payment.Status != PaymentStatus.Unaccounted &&
                     payment.Data.TxHash is null &&
                     !payment.Data.TxLookupDone))
            if (await TryResolveTxHash(client, payment.Data, watch.Address, asset, ct))
                payment.Dirty = true;
    }

    private static VaultPaymentData BuildPaymentData(
        VaultAsset watch,
        ulong networkId,
        AssetDescriptor descriptor,
        LedgerPayment payment,
        int ordinal,
        long balanceBlock,
        HeadInfo head)
    {
        var txHash = payment.TransactionHash;
        return new VaultPaymentData
        {
            Address = watch.Address,
            NetworkId = networkId,
            Asset = watch.Asset,
            PaymentMethodId = descriptor.PaymentMethodId,
            Currency = descriptor.Code,
            Divisibility = descriptor.InvoiceDivisibility,
            RealDivisibility = descriptor.Decimals,
            Ordinal = ordinal,
            Amount = payment.Amount.ToString(),
            PreviousBalance = payment.PreviousBalance.ToString(),
            BalanceAfter = payment.BalanceAfter.ToString(),
            LastBalanceBlock = balanceBlock,
            SeenBlock = head.Number,
            SeenBlockHash = head.Hash,
            TxHash = txHash,
            TxLookupDone = !string.IsNullOrEmpty(txHash)
        };
    }

    private static string WatchLabel(VaultAsset watch) => $"{watch.VaultId}/{watch.Asset}";

    private async Task FlushDirty(
        IInvoiceWriteSession invoiceSession,
        string invoiceId,
        List<PaymentState> payments,
        CancellationToken ct)
    {
        foreach (var p in payments.Where(p => p.Dirty))
        {
            await invoiceSession.UpdatePayment(invoiceId, p.Id, p.Status, p.Data, ct);
            p.Dirty = false;
        }
    }

    /// <summary>
    /// Resolves an observation to a unique native or token transaction when the family supports it.
    /// </summary>
    private async Task<bool> TryResolveTxHash(
        IChainClient client,
        VaultPaymentData data,
        string address,
        AssetId asset,
        CancellationToken ct)
    {
        try
        {
            var transfers = await client.ResolveIncomingTransfers(
                address, asset, data.LastBalanceBlock, data.SeenBlock, ct, targetAmount: data.AmountUnits);
            var hashes = transfers.Select(transfer => transfer.TransactionHash)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            data.TxHash = hashes.Length == 1 ? hashes[0] : null;
            data.TxLookupDone = true;
            logger.LogInformation(
                "Initial transaction-hash lookup for address {Address}: range ({LastBalanceBlock}, {SeenBlock}], amount {Amount}, transfers {TransferCount}, distinct hashes {DistinctHashCount}, selected hash {TransactionHash}, returned hashes {ReturnedHashes}",
                data.Address,
                data.LastBalanceBlock,
                data.SeenBlock,
                data.AmountUnits,
                transfers.Count,
                hashes.Length,
                data.TxHash,
                string.Join(",", hashes.Take(10)));
            return true;
        }
        catch (ChainRpcException ex)
        {
            logger.LogWarning(
                ex,
                "Initial transaction-hash lookup failed for address {Address}: range ({LastBalanceBlock}, {SeenBlock}], amount {Amount}, transient {Transient}",
                data.Address,
                data.LastBalanceBlock,
                data.SeenBlock,
                data.AmountUnits,
                ex.Transient);
            return false;
        }
    }
}
