// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using BTCPayServer.Plugins.MultiChainPayments.Chains;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public sealed class WatchGroupHealth
{
    public ChainKey ChainKey { get; init; }
    public string ChainName { get; init; } = "";
    public string Host { get; set; } = "";
    public long LastBlock { get; set; }
    public DateTimeOffset? LastSuccess { get; set; }
    public DateTimeOffset? LastError { get; set; }
    public string? LastErrorMessage { get; set; }
    public int OpenWatches { get; set; }
    public int Throttled { get; set; }
    public long HeadLag { get; set; }
    public double CycleDurationMilliseconds { get; set; }
    public IReadOnlyDictionary<string, int> RpcCallsPerCycleByMethod { get; set; } =
        new Dictionary<string, int>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, int> WatchesByTier { get; set; } =
        new Dictionary<string, int>(StringComparer.Ordinal);
    public long UnattributedResiduals { get; set; }
}

/// <summary>Live health of the per-RPC watch loops, shown on the sync summary. Holds hosts only, never URLs.</summary>
public sealed class ChainWatchStatus
{
    private readonly ConcurrentDictionary<string, WatchGroupHealth> _groups = new();
    private readonly ConcurrentDictionary<ChainKey, long> _unattributedResiduals = new();

    public void IncrementUnattributedResiduals(ChainKey chainKey) =>
        _unattributedResiduals.AddOrUpdate(chainKey, 1, static (_, count) => count + 1);

    public long UnattributedResiduals(ChainKey chainKey) =>
        _unattributedResiduals.GetValueOrDefault(chainKey);

    public WatchGroupHealth Group(string key, string host, ChainDescriptor chain) =>
        _groups.GetOrAdd(key, _ => new WatchGroupHealth
        {
            ChainKey = chain.Key,
            ChainName = chain.DisplayName,
            Host = host
        });
    public void Remove(string key) => _groups.TryRemove(key, out _);
    public IReadOnlyList<WatchGroupHealth> Groups => _groups.Values.OrderBy(g => g.Host).ToList();
}
