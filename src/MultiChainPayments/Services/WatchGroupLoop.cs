// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public sealed record WatchGroupDefinition(
    ChainKey ChainKey,
    string Key,
    string NetworkId,
    Uri Url,
    HashSet<string> StoreIds,
    IReadOnlyList<KeyValuePair<string, string>>? RpcHeaders = null,
    int MaxLookback = 0);

public sealed class WatchGroupLoop(
    IVaultAssetStore watches,
    ChainRegistry chains,
    ChainFamilyRegistry families,
    ChainOptionsRegistry chainOptions,
    IAssetCatalog assets,
    IBalanceReconciler reconciler,
    MultiChainPaymentsOptions options,
    ChainWatchStatus status,
    TimeProvider timeProvider,
    ILogger<WatchGroupLoop> logger)
{
    private static readonly TimeSpan IdleGroupTimeout = TimeSpan.FromMinutes(5);

    private sealed class GroupState
    {
        public required string Key { get; init; }
        public required string NetworkId { get; init; }
        public required ChainKey ChainKey { get; init; }
        public required Uri Url { get; init; }
        public required IReadOnlyList<Uri> EndpointUrls { get; init; }
        public required IReadOnlyList<IChainClient> Clients { get; init; }
        public required WatchGroupHealth Health { get; init; }
        public required int MaxLookback { get; init; }
        public long? LastBlock { get; set; }
        public HeadInfo? LastHead { get; set; }
        public long? HighestPosition { get; set; }
        public int ActiveEndpointIndex { get; set; }
        public HashSet<int> VerifiedEndpoints { get; } = [];
        public DateTimeOffset IdleSince { get; set; }
    }

    public async Task RunAsync(
        WatchGroupDefinition group,
        Func<CancellationToken, Task<IReadOnlyList<VaultAsset>>> getMembers,
        CancellationToken ct)
    {
        var chain = chains.Get(group.ChainKey);
        var fallbackUrls = chainOptions.Get(chain).RpcFallbackUrls;
        var endpointUrls = new[] { group.Url }
            .Concat(fallbackUrls)
            .DistinctBy(url => url.AbsoluteUri, StringComparer.Ordinal)
            .ToArray();
        var clients = endpointUrls.Select((url, index) =>
            families.Get(chain).CreateClient(chain, url, index == 0 ? group.RpcHeaders : null)).ToArray();
        var state = new GroupState
        {
            Key = group.Key,
            NetworkId = group.NetworkId,
            ChainKey = group.ChainKey,
            Url = group.Url,
            EndpointUrls = endpointUrls,
            Clients = clients,
            Health = status.Group(group.Key, group.Url.Host, chain),
            MaxLookback = group.MaxLookback,
            IdleSince = timeProvider.GetUtcNow()
        };

        try
        {
            state.LastBlock = await watches.GetLastBlock(state.ChainKey, state.Url.AbsoluteUri, state.NetworkId, ct);
            while (!ct.IsCancellationRequested)
            {
                if (!await TryPollGroup(state, getMembers, ct))
                    return;
                await Task.Delay(chainOptions.Get(chain).BlockPollInterval, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            status.Remove(group.Key);
        }
    }

    private async Task<bool> TryPollGroup(
        GroupState state,
        Func<CancellationToken, Task<IReadOnlyList<VaultAsset>>> getMembers,
        CancellationToken ct)
    {
        var client = state.Clients[state.ActiveEndpointIndex];
        using var rpcCalls = RpcCallCounter.BeginCycle();
        var startedAt = timeProvider.GetUtcNow();
        try
        {
            var members = await getMembers(ct);
            state.Health.OpenWatches = members.Count;
            state.Health.WatchesByTier = members
                .GroupBy(watch => watch.Tier.ToString())
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            if (members.Count == 0)
                return timeProvider.GetUtcNow() - state.IdleSince <= IdleGroupTimeout;

            state.IdleSince = timeProvider.GetUtcNow();
            if (!state.VerifiedEndpoints.Contains(state.ActiveEndpointIndex))
            {
                await client.VerifyNetwork(ct);
                state.VerifiedEndpoints.Add(state.ActiveEndpointIndex);
            }

            var throttled = await ScanTip(state, members, client, ct);
            state.Health.Host = state.EndpointUrls[state.ActiveEndpointIndex].Host;
            state.Health.LastBlock = state.LastBlock!.Value;
            state.Health.Throttled = throttled;
            state.Health.LastSuccess = timeProvider.GetUtcNow();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordFailure(state, ex);
            if (ex is ChainRpcException && state.Clients.Count > 1)
            {
                state.ActiveEndpointIndex = (state.ActiveEndpointIndex + 1) % state.Clients.Count;
                state.LastHead = null;
                state.HighestPosition = null;
            }
            return true;
        }
        finally
        {
            state.Health.CycleDurationMilliseconds =
                (timeProvider.GetUtcNow() - startedAt).TotalMilliseconds;
            state.Health.RpcCallsPerCycleByMethod = rpcCalls.Snapshot();
            state.Health.UnattributedResiduals = status.UnattributedResiduals(state.ChainKey);
        }
    }

    private void RecordFailure(GroupState state, Exception ex)
    {
        state.Health.LastError = timeProvider.GetUtcNow();
        state.Health.LastErrorMessage = ex is ChainRpcException ? ex.Message : "Unexpected error, see server log";

        if (ex is ChainRpcException)
            logger.LogWarning(ex, "{Chain} watch loop for {Host}: {Message}", state.ChainKey, state.Url.Host, ex.Message);
        else
            logger.LogError(ex, "{Chain} watch loop failed for {Host}", state.ChainKey, state.Url.Host);
    }

    private async Task<int> ScanTip(
        GroupState state,
        IReadOnlyList<VaultAsset> members,
        IChainClient client,
        CancellationToken ct)
    {
        var chain = chains.Get(state.ChainKey);
        var timing = chainOptions.Get(chain);
        var headInfo = await client.GetHead(ct);
        var reorgDetected = state.LastHead is { } lastHead &&
                            (headInfo.Number < lastHead.Number ||
                             headInfo.Number == lastHead.Number &&
                             !string.Equals(headInfo.Hash, lastHead.Hash, StringComparison.OrdinalIgnoreCase));
        var checkpoint = state.LastBlock ?? members.Min(watch => watch.StartBlock);
        reorgDetected |= state.LastBlock is { } lastBlock && headInfo.Number < lastBlock;
        if (reorgDetected)
            state.HighestPosition = null;

        state.Health.HeadLag = Math.Max(0, headInfo.Number - checkpoint);
        var codec = families.Get(chain).Addresses;
        IReadOnlyList<VaultAsset> scanMembers = members
            .Where(watch => client.Capabilities.NativeDiscovery == NativeDepositDiscovery.BlockScan ||
                            !AssetId.FromKey(watch.Asset, codec).IsNative)
            .Where(watch => assets.Find(watch.ChainKey, AssetId.FromKey(watch.Asset, codec)) is not null)
            .ToArray();
        var watched = new WatchedSet(scanMembers.Select(watch =>
                new WatchedAsset(watch.Address, AssetId.FromKey(watch.Asset, codec)))
            .Distinct()
            .ToList());
        var incoming = (await watches.GetPendingScanTransfers(
                state.ChainKey, state.Url.AbsoluteUri, state.NetworkId, ct))
            .Select(transfer => ToIncomingTransfer(transfer, codec))
            .ToList();
        if (scanMembers.Count > 0)
        {
            var floor = scanMembers.Min(watch =>
                watch.BalanceBlock > 0 ? watch.BalanceBlock : watch.StartBlock);
            var next = state.MaxLookback == 0
                ? headInfo.Number
                : Math.Max(checkpoint + 1, floor + 1);
            if (state.MaxLookback > 0)
                next = Math.Max(next, Math.Max(0, headInfo.Number - state.MaxLookback));
            while (next <= headInfo.Number)
            {
                var to = Math.Min(headInfo.Number, next + timing.CatchUpScanBlocks - 1L);
                var scannedTransfers = await client.ScanIncoming(next, to, watched, ct);
                await watches.SaveScanProgress(
                    state.ChainKey,
                    state.Url.AbsoluteUri,
                    state.NetworkId,
                    to,
                    scannedTransfers.Select(ToPendingScanTransfer).Distinct().ToArray(),
                    ct);
                incoming.AddRange(scannedTransfers);
                state.LastBlock = to;
                state.Health.LastBlock = to;
                state.Health.HeadLag = Math.Max(0, headInfo.Number - to);
                next = to + 1;
            }
        }

        var incomingTargets = incoming
            .Select(transfer => (Address: transfer.Address, Asset: transfer.Asset.Key))
            .ToHashSet();
        bool IsIncoming(VaultAsset watch) => incomingTargets.Contains((watch.Address, watch.Asset));
        bool IsDue(VaultAsset watch)
        {
            if (reorgDetected)
                return true;

            var descriptor = assets.Find(
                watch.ChainKey, AssetId.FromKey(watch.Asset, codec));
            if (descriptor is null)
                return false;
            if (client.Capabilities.NativeDiscovery == NativeDepositDiscovery.BalanceHistory &&
                descriptor.Id.IsNative)
                return true;

            var interval = watch.Tier switch
            {
                VaultAssetTier.Grace => timing.GracePollBlocks,
                VaultAssetTier.Dormant => timing.GracePollBlocks * 10,
                _ => descriptor.Id.IsNative || descriptor.PollEveryBlock ||
                     watch.NextLifecycleCheckAt is null
                    ? 1
                    : timing.TokenSafetyPollBlocks
            };
            return headInfo.Number - watch.BalanceBlock >= interval;
        }

        var due = members
            .Where(watch => watch.Tier != VaultAssetTier.Closed &&
                            (IsIncoming(watch) || IsDue(watch)))
            .ToArray();
        static IOrderedEnumerable<VaultAsset> Order(IEnumerable<VaultAsset> candidates) =>
            candidates.OrderBy(watch => watch.Tier).ThenBy(watch => watch.BalanceBlock);

        var incomingWatches = Order(due.Where(IsIncoming)).ToArray();
        var pollingWatches = Order(due.Where(watch => !IsIncoming(watch))).ToArray();
        var selectedPollCount = Math.Min(
            pollingWatches.Length,
            Math.Max(0, Math.Max(1, options.MaxWatchesPerGroup) - incomingWatches.Length));
        var selected = incomingWatches.Concat(pollingWatches.Take(selectedPollCount)).ToArray();
        var throttled = due.Length - selected.Length;
        if (selected.Length > 0)
        {
            var transfersByTarget = incoming
                .GroupBy(transfer => (Address: transfer.Address, Asset: transfer.Asset.Key))
                .ToDictionary(group => group.Key, group => (IReadOnlyList<IncomingTransfer>)group.ToArray());
            var work = selected
                .Select(watch =>
                {
                    var matchingTransfers =
                        transfersByTarget.GetValueOrDefault((watch.Address, watch.Asset)) ?? [];
                    return new WatchWork(watch, null, matchingTransfers);
                })
                .ToArray();
            state.HighestPosition = await reconciler.Reconcile(
                client, headInfo, work, timeProvider.GetUtcNow(), ct, state.HighestPosition);
        }

        if (incoming.Count > 0 && incomingTargets.All(target =>
            members.Where(watch =>
                    string.Equals(watch.Address, target.Address, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(watch.Asset, target.Asset, StringComparison.OrdinalIgnoreCase))
                .All(watch => watch.Tier == VaultAssetTier.Closed || watch.BalanceBlock >= headInfo.Number)))
        {
            await watches.ClearPendingScanTransfers(
                state.ChainKey, state.Url.AbsoluteUri, state.NetworkId, ct);
        }

        logger.LogDebug(
            "Observed {WatchCount} of {DueWatchCount} due vault watches; deferred {ThrottledWatchCount}",
            selected.Length, due.Length, throttled);
        state.LastBlock = headInfo.Number;
        if (reorgDetected)
            await watches.RewindLastBlock(
                state.ChainKey, state.Url.AbsoluteUri, state.NetworkId, headInfo.Number, ct);
        else
            await watches.SaveLastBlock(
                state.ChainKey, state.Url.AbsoluteUri, state.NetworkId, headInfo.Number, ct);
        state.LastHead = headInfo;
        return throttled;
    }

    private static PendingScanTransfer ToPendingScanTransfer(IncomingTransfer transfer) =>
        new(
            transfer.BlockNumber,
            transfer.Address,
            transfer.Asset.Key,
            transfer.TransactionHash,
            transfer.TransferIndex,
            transfer.Value);

    private static IncomingTransfer ToIncomingTransfer(
        PendingScanTransfer transfer,
        IAddressCodec addresses) =>
        new(
            transfer.BlockNumber,
            transfer.Address,
            AssetId.FromKey(transfer.AssetKey, addresses),
            transfer.TransactionHash,
            transfer.TransferIndex,
            transfer.Value);
}
