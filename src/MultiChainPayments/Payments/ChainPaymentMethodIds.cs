// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using BTCPayServer.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;

namespace BTCPayServer.Plugins.MultiChainPayments.Payments;

public static class ChainPaymentMethodIds
{
    public static PaymentMethodId Native(ChainDescriptor chain) =>
        new(chain.PaymentMethodIdFor(chain.Native.Code));
}
