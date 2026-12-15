// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Tvm;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains;

public static class ChainAddressCodecs
{
    private static readonly IReadOnlyDictionary<ChainFamily, IAddressCodec> Codecs =
        new Dictionary<ChainFamily, IAddressCodec>
    {
        [ChainFamily.Evm] = EvmAddressCodec.Instance,
        [ChainFamily.Tvm] = TvmAddressCodec.Instance
    };

    public static IAddressCodec Get(ChainFamily family) =>
        Codecs.TryGetValue(family, out var codec)
            ? codec
            : throw new ArgumentOutOfRangeException(nameof(family), family, "Unsupported chain family.");
}
