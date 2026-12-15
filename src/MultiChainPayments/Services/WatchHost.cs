// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

/// <summary>Plans per-store RPC groups and supervises one loop per (chain, RPC URL).</summary>
public sealed class WatchHost(
    IVaultAssetStore watches,
    IChainStoreSettings settings,
    ChainRegistry chains,
    WatchGroupLoop groupLoop,
    WatchMaintenance maintenance,
    MultiChainPaymentsOptions options,
    TimeProvider timeProvider,
    ILogger<WatchHost> logger) : BackgroundService
{
    private static readonly TimeSpan GroupRefresh = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LifecycleSweepInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ClosedWatchPruneInterval = TimeSpan.FromHours(24);

    private DateTimeOffset _lastLifecycleSweepAt;
    private DateTimeOffset _lastClosedWatchPruneAt;
    private DateTimeOffset _lastRpcLimitWarningAt;
    private readonly ConcurrentDictionary<string, GroupRunner> _groups = new();

    private sealed class GroupCandidate(
        ChainKey chainKey,
        string key,
        string networkId,
        Uri url,
        IReadOnlyList<KeyValuePair<string, string>>? rpcHeaders)
    {
        public ChainKey ChainKey { get; } = chainKey;
        public string Key { get; } = key;
        public string NetworkId { get; } = networkId;
        public Uri Url { get; } = url;
        public IReadOnlyList<KeyValuePair<string, string>>? RpcHeaders { get; } = rpcHeaders;
        public HashSet<string> StoreIds { get; } = new(StringComparer.Ordinal);
        public int WatchCount { get; set; }
        public int MaxLookback { get; set; } = int.MaxValue;

        public void IncludeLookback(int maxLookback) =>
            MaxLookback = Math.Min(MaxLookback, maxLookback);
    }

    private sealed class GroupRunner(HashSet<string> storeIds, CancellationTokenSource cancellation)
    {
        private readonly object _gate = new();
        private HashSet<string> _storeIds = storeIds;

        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task Task { get; set; } = Task.CompletedTask;

        public void UpdateStoreIds(HashSet<string> storeIds)
        {
            lock (_gate)
                _storeIds = storeIds;
        }

        public HashSet<string> StoreIds
        {
            get
            {
                lock (_gate)
                    return new HashSet<string>(_storeIds, StringComparer.Ordinal);
            }
        }

        public void Cancel() => Cancellation.Cancel();
        public void Dispose() => Cancellation.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Retry("bootstrap", () => maintenance.Bootstrap(stoppingToken), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var snapshot = await Snapshot(stoppingToken);
                var now = timeProvider.GetUtcNow();
                if (now - _lastLifecycleSweepAt >= LifecycleSweepInterval)
                {
                    await maintenance.SweepLifecycle(stoppingToken);
                    _lastLifecycleSweepAt = now;
                }
                if (now - _lastClosedWatchPruneAt >= ClosedWatchPruneInterval)
                {
                    await maintenance.PruneClosedWatches(stoppingToken);
                    _lastClosedWatchPruneAt = now;
                }

                var groups = await GroupKeys(snapshot);
                var desired = groups.ToDictionary(group => group.Key, StringComparer.Ordinal);
                foreach (var (key, runner) in _groups)
                {
                    if (desired.TryGetValue(key, out var group))
                        runner.UpdateStoreIds(group.StoreIds);
                    else
                        runner.Cancel();
                }

                foreach (var (key, runner) in _groups)
                    if (runner.Task.IsCompleted &&
                        ((ICollection<KeyValuePair<string, GroupRunner>>)_groups)
                        .Remove(new KeyValuePair<string, GroupRunner>(key, runner)))
                        runner.Dispose();

                foreach (var group in groups)
                {
                    if (_groups.ContainsKey(group.Key))
                        continue;
                    if (_groups.Count >= Math.Max(1, options.MaxRpcGroups))
                    {
                        LogRpcLimitWarning(1);
                        continue;
                    }

                    var runner = new GroupRunner(
                        group.StoreIds, CancellationTokenSource.CreateLinkedTokenSource(stoppingToken));
                    if (_groups.TryAdd(group.Key, runner))
                        runner.Task = RunGroup(group, runner);
                    else
                        runner.Dispose();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Failed to refresh MultiChainPayments watch groups");
            }
            await Task.Delay(GroupRefresh, stoppingToken).ContinueWith(_ => { });
        }

        foreach (var runner in _groups.Values)
            runner.Cancel();
        await Task.WhenAll(_groups.Values.Select(runner => runner.Task.ContinueWith(_ => { })));
        foreach (var runner in _groups.Values)
            runner.Dispose();
        _groups.Clear();
    }

    private async Task<IReadOnlyList<VaultAsset>> Snapshot(CancellationToken ct)
    {
        var openWatches = new List<VaultAsset>();
        foreach (var chain in chains.Chains)
            openWatches.AddRange(await watches.GetOpenVaultAssets(chain.Key, ct));
        return openWatches;
    }

    private async Task<List<WatchGroupDefinition>> GroupKeys(IReadOnlyList<VaultAsset> snapshot)
    {
        var candidates = new Dictionary<string, GroupCandidate>(StringComparer.Ordinal);
        foreach (var storeWatches in snapshot.GroupBy(watch => (watch.StoreId, watch.ChainKey)))
            if (await settings.GetContext(storeWatches.Key.StoreId, storeWatches.Key.ChainKey) is { } context)
            {
                var networkId = context.Chain.NetworkId.ToString(CultureInfo.InvariantCulture);
                var key = GroupKey(context.ChainKey, networkId, context.RpcUrl, context.RpcHeaders);
                if (!candidates.TryGetValue(key, out var candidate))
                    candidates.Add(key, candidate = new GroupCandidate(
                        context.ChainKey, key, networkId, context.RpcUrl, context.RpcHeaders));
                candidate.IncludeLookback(context.MaxLookback);
                candidate.StoreIds.Add(storeWatches.Key.StoreId);
                candidate.WatchCount += storeWatches.Count();
            }

        var maxGroups = Math.Max(1, options.MaxRpcGroups);
        var result = new List<WatchGroupDefinition>();
        var skipped = 0;

        foreach (var candidate in candidates.Values
                     .OrderByDescending(candidate => candidate.WatchCount)
                     .ThenBy(candidate => candidate.Key, StringComparer.Ordinal))
        {
            if (result.Count >= maxGroups)
            {
                skipped++;
                continue;
            }

            result.Add(new WatchGroupDefinition(
                candidate.ChainKey, $"{candidate.Key}|lookback:{candidate.MaxLookback}", candidate.NetworkId,
                candidate.Url, candidate.StoreIds, candidate.RpcHeaders, candidate.MaxLookback));
        }

        LogRpcLimitWarning(skipped);
        return result;
    }

    private void LogRpcLimitWarning(int skipped)
    {
        if (skipped == 0 || timeProvider.GetUtcNow() - _lastRpcLimitWarningAt < TimeSpan.FromMinutes(1))
            return;
        _lastRpcLimitWarningAt = timeProvider.GetUtcNow();
        logger.LogWarning(
            "Skipped {Count} MultiChainPayments RPC groups because the configured group limit was reached", skipped);
    }

    private Task<IReadOnlyList<VaultAsset>> WatchesOfGroup(
        WatchGroupDefinition group,
        GroupRunner runner,
        CancellationToken ct) =>
        watches.GetOpenVaultAssets(group.ChainKey, runner.StoreIds, ct);

    private static string GroupKey(
        ChainKey chainKey,
        string networkId,
        Uri url,
        IReadOnlyList<KeyValuePair<string, string>>? rpcHeaders) =>
        $"{chainKey.Value}|{networkId}|{url.AbsoluteUri}|{RpcHeaderParser.Fingerprint(rpcHeaders)}";

    private Task RunGroup(WatchGroupDefinition group, GroupRunner runner) =>
        Task.Run(() => groupLoop.RunAsync(
                group,
                ct => WatchesOfGroup(group, runner, ct),
                runner.Cancellation.Token),
            runner.Cancellation.Token);

    private async Task Retry(string what, Func<Task> action, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await action();
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "MultiChainPayments {What} failed, retrying", what);
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ContinueWith(_ => { });
            }
        }
    }
}
