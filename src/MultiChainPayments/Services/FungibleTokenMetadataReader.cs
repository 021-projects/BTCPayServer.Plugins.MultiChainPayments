// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public sealed record FungibleTokenMetadataResult(int? Divisibility, string? Error)
{
    public bool Succeeded => Divisibility.HasValue;
}

public interface IFungibleTokenMetadataReader
{
    Task<FungibleTokenMetadataResult> ReadDivisibility(
        string chainKey,
        string contractAddress,
        CancellationToken cancellationToken);
}

public sealed class FungibleTokenMetadataReader(
    StoreRepository stores,
    PaymentMethodHandlerDictionary handlers,
    ChainFamilyRegistry families,
    IChainStoreSettings chainSettings,
    ChainRegistry chainRegistry) : IFungibleTokenMetadataReader
{
    public async Task<FungibleTokenMetadataResult> ReadDivisibility(
        string chainKey,
        string contractAddress,
        CancellationToken cancellationToken)
    {
        var chain = chainRegistry.Get(new ChainKey(chainKey));
        var networkId = chain.NetworkId;
        if (networkId == 0)
            return Failure($"Token metadata lookup is not supported for {chain.DisplayName}.");

        var hasConfiguredRpc = false;
        foreach (var store in await stores.GetStores())
        {
            var config = store.GetPaymentMethodConfig<ChainPaymentMethodConfig>(
                ChainPaymentMethodIds.Native(chain), handlers);
            if (config?.IsConfigured != true)
                continue;
            hasConfiguredRpc = true;
            if (config.NetworkId != networkId)
                continue;

            try
            {
                var context = await chainSettings.GetContext(store.Id, chain.Key);
                if (context is null)
                    continue;
                var client = families.Get(chain).CreateClient(chain, context.RpcUrl, context.RpcHeaders);
                await client.VerifyNetwork(cancellationToken);
                var metadata = await client.GetTokenMetadata(contractAddress, cancellationToken);
                return new FungibleTokenMetadataResult(metadata.Decimals, null);
            }
            catch (ChainRpcException ex)
            {
                return Failure(
                    $"Could not validate the token contract using the configured {chain.DisplayName} RPC: {ex.Message}");
            }
            catch (FormatException)
            {
                return Failure("The token returned an invalid decimals value.");
            }
        }

        return hasConfiguredRpc
            ? Failure($"No configured {chain.DisplayName} RPC is available.")
            : Failure($"Configure {chain.DisplayName} RPC settings for at least one store before adding tokens.");
    }

    private static FungibleTokenMetadataResult Failure(string error) => new(null, error);
}
