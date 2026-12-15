// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System.Collections.Generic;
using System.Linq;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Payments;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public sealed class ChainSyncStatus : ISyncStatus
{
    public string PaymentMethodId { get; set; } = "";
    public string ChainName { get; set; } = "";
    public bool Available { get; init; }
    public string Host { get; init; } = "";
}

public sealed class ChainSyncSummaryProvider(ChainWatchStatus status, ChainRegistry chains) : ISyncSummaryProvider
{
    public string Partial => "MultiChainPayments/ChainSyncSummary";

    public bool AllAvailable() => status.Groups.All(IsHealthy);

    public IEnumerable<ISyncStatus> GetStatuses() =>
        status.Groups.Select(group => new ChainSyncStatus
        {
            PaymentMethodId = ChainPaymentMethodIds.Native(chains.Get(group.ChainKey)).ToString(),
            ChainName = group.ChainName,
            Available = IsHealthy(group),
            Host = group.Host
        });

    private static bool IsHealthy(WatchGroupHealth g) =>
        g.LastSuccess is not null && (g.LastError is null || g.LastError <= g.LastSuccess) && g.Throttled == 0;
}
