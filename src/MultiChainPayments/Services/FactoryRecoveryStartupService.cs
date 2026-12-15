// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Services.Stores;
using Microsoft.Extensions.Hosting;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public sealed class FactoryRecoveryStartupService(
    StoreRepository stores,
    ChainRegistry chains,
    IChainStoreSettings settings,
    IVaultStore allocations,
    IIndexRecovery recovery) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var allStores = await stores.GetStores();
        foreach (var store in allStores)
        {
            foreach (var chain in chains.Chains)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await settings.GetContext(store.Id, chain.Key) is not { } context)
                    continue;

                var state = await allocations.GetScope(store.Id, chain.Key, cancellationToken);
                if (state is null ||
                    !string.Equals(state.Wallet, context.Wallet, StringComparison.Ordinal) ||
                    !string.Equals(state.Factory, context.Factory, StringComparison.Ordinal))
                    recovery.Trigger(context);
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
