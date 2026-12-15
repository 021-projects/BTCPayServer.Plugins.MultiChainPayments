// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using BTCPayServer.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;

namespace BTCPayServer.Plugins.MultiChainPayments.Payments;

public interface IVaultPaymentMethodHandler : IPaymentMethodHandler
{
    ChainKey ChainKey { get; }
    AssetId VaultAsset { get; }
}
