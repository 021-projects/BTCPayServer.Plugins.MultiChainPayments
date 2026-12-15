// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Events;
using BTCPayServer.HostedServices;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public sealed class StoreRemovedHostedService(
    EventAggregator eventAggregator,
    IVaultStore allocations,
    ILogger<StoreRemovedHostedService> logger)
    : EventHostedServiceBase(eventAggregator, logger)
{
    protected override void SubscribeToEvents() => Subscribe<StoreEvent.Removed>();

    protected override Task ProcessEvent(object evt, CancellationToken cancellationToken) =>
        evt is StoreEvent.Removed removed
            ? allocations.DeleteStoreData(removed.StoreId, cancellationToken)
            : Task.CompletedTask;
}
