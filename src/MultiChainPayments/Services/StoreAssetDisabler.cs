// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Services.Stores;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public interface IStoreAssetDisabler
{
    Task Disable(string storeId, ChainKey chainKey, AssetId asset, CancellationToken ct = default);
}

public sealed class StoreAssetDisabler(
    StoreRepository stores,
    IAssetCatalog assets,
    ILogger<StoreAssetDisabler> logger) : IStoreAssetDisabler
{
    public async Task Disable(string storeId, ChainKey chainKey, AssetId asset, CancellationToken ct = default)
    {
        var descriptor = assets.Find(chainKey, asset) ??
                         throw new InvalidOperationException($"Asset {asset.Key} on chain {chainKey} is missing from the asset catalog.");
        var store = await stores.FindStore(storeId);
        if (store is null)
            throw new InvalidOperationException($"Store {storeId} no longer exists while disabling asset {asset.Key}.");

        var paymentMethodId = new PaymentMethodId(descriptor.PaymentMethodId);
        var blob = store.GetStoreBlob();
        var changed = !blob.IsExcluded(paymentMethodId);
        if (changed)
            blob.SetExcluded(paymentMethodId, true);

        if (!asset.IsNative)
        {
            var tokenConfig = store.GetPaymentMethodConfig(paymentMethodId);
            if (tokenConfig is not null && tokenConfig is not JObject)
                throw new InvalidOperationException($"Store {storeId} has invalid configuration for asset {asset.Key}.");

            var tokenSettings = tokenConfig is JObject configured
                ? (JObject)configured.DeepClone()
                : new JObject();
            if (tokenSettings["Enabled"]?.Value<bool>() != false)
            {
                tokenSettings["Enabled"] = false;
                store.SetPaymentMethodConfig(paymentMethodId, tokenSettings);
                changed = true;
            }
        }

        if (!changed)
            return;

        store.SetStoreBlob(blob);
        await stores.UpdateStore(store);

        logger.LogWarning(
            "Disabled asset {AssetCode} ({Asset}) for store {StoreId} on chain {ChainKey} after balance reads failed",
            descriptor.Code, asset.Key, storeId, chainKey.Value);
    }
}
