// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

/// <summary>Everything the allocator, recovery and watcher need about one store's chain setup.</summary>
public sealed record ChainStoreContext(
    string StoreId,
    ChainDescriptor Chain,
    string Wallet,
    string Factory,
    Uri RpcUrl,
    IReadOnlyList<KeyValuePair<string, string>>? RpcHeaders = null,
    int MaxLookback = 0)
{
    public ChainKey ChainKey => Chain.Key;
}

public sealed record RecoveryResult(long NextIndex, long Scanned, bool CapReached);

public enum IndexRecoveryState
{
    Running,
    Completed,
    Failed
}

public sealed record IndexRecoveryStatus(
    IndexRecoveryState State,
    long? CurrentIndex = null,
    long? NextIndex = null,
    long? Scanned = null,
    bool CapReached = false,
    long? UnusedAddressesScanned = null);

public interface IIndexRecovery
{
    /// <summary>Scans the factory for used vaults of the wallet and computes the next safe index (does not persist).</summary>
    Task<RecoveryResult> Scan(IChainClient client, ChainStoreContext ctx, long currentNextIndexIfSameWallet, CancellationToken ct = default);

    /// <summary>Scans and persists the state. Never lowers the index of an unchanged wallet.</summary>
    Task<RecoveryResult> RecoverAndSave(ChainStoreContext ctx, CancellationToken ct = default);

    /// <summary>Starts or replaces a recovery in the background for a store.</summary>
    void Trigger(ChainStoreContext ctx);

    bool IsRunning(string storeId, ChainKey chainKey);
    IndexRecoveryStatus? GetStatus(string storeId, ChainKey chainKey);
}

public sealed class IndexRecovery(
    IVaultStore store,
    ChainFamilyRegistry families,
    ChainOptionsRegistry chainOptions,
    IStoreAssetDisabler assetDisabler,
    MultiChainPaymentsOptions options,
    TimeProvider timeProvider,
    ILogger<IndexRecovery> logger) : IIndexRecovery
{
    private sealed class RecoveryRun(ChainStoreContext context)
    {
        public ChainStoreContext Context { get; } = context;
        public CancellationTokenSource Cancellation { get; } = new();
    }

    private sealed class RecoveryJob
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public RecoveryRun? Current { get; set; }
    }

    public const int RecoveryChunkSize = 10;
    public const int RequiredUnusedAddressGap = 100;
    private readonly ConcurrentDictionary<string, RecoveryJob> _jobs = new();
    private readonly ConcurrentDictionary<string, IndexRecoveryStatus> _statuses = new();

    public Task<RecoveryResult> Scan(
        IChainClient client,
        ChainStoreContext ctx,
        long currentNextIndexIfSameWallet,
        CancellationToken ct = default) =>
        ScanCore(client, ctx, currentNextIndexIfSameWallet, null, ct);

    private async Task<RecoveryResult> ScanCore(
        IChainClient client,
        ChainStoreContext ctx,
        long currentNextIndexIfSameWallet,
        Action<long, long>? reportProgress,
        CancellationToken ct)
    {
        long from = 0;
        long lastUsed = -1;
        long scanned = 0;
        long consecutiveUnused = 0;
        var capReached = false;
        var maxScan = Math.Max(0, options.MaxRecoveryScan);
        var disabledAssets = new HashSet<AssetId>();

        logger.LogInformation("Starting index recovery for wallet {Wallet}", ctx.Wallet);

        // Scan in small RPC batches until 100 consecutive addresses have no native or tracked-token balance.
        while (consecutiveUnused < RequiredUnusedAddressGap && scanned < maxScan)
        {
            ct.ThrowIfCancellationRequested();
            reportProgress?.Invoke(from, consecutiveUnused);
            var batchSize = (int)Math.Min(RecoveryChunkSize, maxScan - scanned);
            var batch = families.Get(ctx.Chain).Vaults.PredictRange(
                chainOptions.Get(ctx.Chain).Deployment, ctx.Wallet, from, batchSize);
            IReadOnlyList<bool> used;
            while (true)
            {
                try
                {
                    used = await client.GetVaultUsage(batch, ct, disabledAssets);
                    break;
                }
                catch (AssetBalanceReadException exception)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!disabledAssets.Add(exception.Asset))
                        throw;

                    var failures = string.Join("; ", exception.Failures.Select(failure =>
                        $"{failure.Address} (error data: {failure.ErrorData ?? "unavailable"})"));
                    logger.LogWarning(
                        exception,
                        "Disabling asset after balance reads failed during index recovery for store {StoreId}, chain {Chain} ({ChainKey}), wallet {Wallet}, factory {Factory}, RPC {RpcUrl}, index {Index}, asset {Asset}, failed reads {FailedReads}",
                        ctx.StoreId, ctx.Chain.DisplayName, ctx.ChainKey.Value, ctx.Wallet, ctx.Factory,
                        ctx.RpcUrl, from, exception.Asset.Key, failures);
                    await assetDisabler.Disable(ctx.StoreId, ctx.ChainKey, exception.Asset, ct);
                }
            }

            for (var i = 0; i < batch.Count; i++)
            {
                if (!used[i])
                {
                    consecutiveUnused++;
                    continue;
                }

                consecutiveUnused = 0;
                lastUsed = from + i;
            }

            scanned += batch.Count;
            from += batch.Count;
        }

        if (consecutiveUnused < RequiredUnusedAddressGap && scanned >= maxScan)
        {
            capReached = true;
            logger.LogWarning("Index recovery for store {StoreId} hit the scan cap of {Cap} indexes; possible dust attack",
                ctx.StoreId, options.MaxRecoveryScan);
        }

        // Phase 2: starting after the last used index, skip addresses that BTCPay already handed out.
        var next = capReached ? from : lastUsed + 1;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = families.Get(ctx.Chain).Vaults.PredictRange(
                chainOptions.Get(ctx.Chain).Deployment, ctx.Wallet, next, RecoveryChunkSize);
            var allocated = await store.FilterAllocated(ctx.ChainKey, batch.ToList(), ct);
            var free = -1;
            for (var i = 0; i < batch.Count; i++)
            {
                if (allocated.Contains(batch[i]))
                    continue;
                free = i;
                break;
            }

            if (free >= 0)
            {
                next += free;
                break;
            }

            next += RecoveryChunkSize;
        }

        return new RecoveryResult(Math.Max(next, currentNextIndexIfSameWallet), scanned, capReached);
    }

    public Task<RecoveryResult> RecoverAndSave(ChainStoreContext ctx, CancellationToken ct = default) =>
        RecoverAndSave(ctx, null, ct);

    private async Task<RecoveryResult> RecoverAndSave(
        ChainStoreContext ctx,
        Action<long, long>? reportProgress,
        CancellationToken ct)
    {
        var client = families.Get(ctx.Chain).CreateClient(ctx.Chain, ctx.RpcUrl, ctx.RpcHeaders);
        var state = await store.GetScope(ctx.StoreId, ctx.ChainKey, ct);
        var same = state is not null && state.Wallet == ctx.Wallet && state.Factory == ctx.Factory;
        var result = await ScanCore(client, ctx, same ? state!.NextIndex : 0, reportProgress, ct);
        ct.ThrowIfCancellationRequested();
        await store.UpsertScope(new VaultScope
        {
            StoreId = ctx.StoreId,
            Wallet = ctx.Wallet,
            Factory = ctx.Factory,
            ChainKey = ctx.ChainKey,
            NextIndex = result.NextIndex,
            UpdatedAt = timeProvider.GetUtcNow()
        }, ct);
        return result;
    }

    public void Trigger(ChainStoreContext ctx)
    {
        var key = $"{ctx.StoreId}/{ctx.ChainKey.Value}";
        var job = _jobs.GetOrAdd(key, _ => new RecoveryJob());
        RecoveryRun run;
        lock (job)
        {
            job.Current?.Cancellation.Cancel();
            run = new RecoveryRun(ctx);
            job.Current = run;
            _statuses[key] = new IndexRecoveryStatus(IndexRecoveryState.Running);
        }

        _ = Task.Run(() => RunRecovery(key, job, run));
    }

    private async Task RunRecovery(string key, RecoveryJob job, RecoveryRun run)
    {
        await job.Gate.WaitAsync();
        try
        {
            if (run.Cancellation.IsCancellationRequested)
                return;

            try
            {
                var result = await RecoverAndSave(
                    run.Context,
                    (index, unused) => ReportProgress(key, job, run, index, unused),
                    run.Cancellation.Token);
                lock (job)
                {
                    if (job.Current != run)
                        return;
                    _statuses[key] = new IndexRecoveryStatus(
                        IndexRecoveryState.Completed,
                        NextIndex: result.NextIndex,
                        Scanned: result.Scanned,
                        CapReached: result.CapReached);
                    job.Current = null;
                }
                logger.LogInformation("Index recovery for store {StoreId} finished at index {Index}",
                    run.Context.StoreId, result.NextIndex);
            }
            catch (OperationCanceledException) when (run.Cancellation.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                lock (job)
                {
                    if (job.Current == run)
                    {
                        _statuses[key] = new IndexRecoveryStatus(IndexRecoveryState.Failed);
                        job.Current = null;
                    }
                }
                logger.LogWarning(e, "Index recovery for store {StoreId} failed", run.Context.StoreId);
            }
        }
        finally
        {
            job.Gate.Release();
            run.Cancellation.Dispose();
        }
    }

    private void ReportProgress(string key, RecoveryJob job, RecoveryRun run, long index, long unusedAddressesScanned)
    {
        lock (job)
        {
            if (job.Current == run)
                _statuses[key] = new IndexRecoveryStatus(
                    IndexRecoveryState.Running,
                    CurrentIndex: index,
                    UnusedAddressesScanned: unusedAddressesScanned);
        }
    }

    public bool IsRunning(string storeId, ChainKey chainKey) =>
        GetStatus(storeId, chainKey)?.State == IndexRecoveryState.Running;

    public IndexRecoveryStatus? GetStatus(string storeId, ChainKey chainKey) =>
        _statuses.GetValueOrDefault($"{storeId}/{chainKey.Value}");
}
