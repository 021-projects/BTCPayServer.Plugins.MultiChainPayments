// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

namespace BTCPayServer.Plugins.MultiChainPayments.Chains;

public sealed record AssetDescriptor(
    ChainKey ChainKey,
    AssetId Id,
    string Code,
    string Name,
    string Symbol,
    string PaymentMethodId,
    int InvoiceDivisibility,
    int Decimals,
    string? Icon,
    bool PollEveryBlock = false);

public interface IAssetCatalog
{
    AssetDescriptor? Find(ChainKey chainKey, AssetId asset);
}
