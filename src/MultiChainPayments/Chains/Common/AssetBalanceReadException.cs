// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System.Collections.Generic;
using System.Linq;
using BTCPayServer.Plugins.MultiChainPayments.Chains;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains.Common;

public sealed record BalanceReadFailure(string Address, string? ErrorData);

public sealed class AssetBalanceReadException : ChainRpcException
{
    public AssetBalanceReadException(AssetId asset, IReadOnlyList<BalanceReadFailure> failures)
        : base($"Balance reads failed for asset {asset.Key} at {string.Join(", ", failures.Select(failure => failure.Address))}.")
    {
        Asset = asset;
        Failures = failures;
    }

    public AssetId Asset { get; }
    public IReadOnlyList<BalanceReadFailure> Failures { get; }
}
