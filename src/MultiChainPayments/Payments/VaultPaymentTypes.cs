// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.MultiChainPayments.Payments;

/// <summary>
/// Stored in a chain's native payment method config, including the editable RPC URL.
/// </summary>
public class ChainPaymentMethodConfig
{
    public string? Wallet { get; set; }
    public ulong NetworkId { get; set; }
    public string? RpcUrl { get; set; }
    
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Include)]
    public int? RequiredConfirmations { get; set; }

    [JsonIgnore]
    public bool IsConfigured =>
        !string.IsNullOrEmpty(Wallet) && NetworkId > 0;
}

/// <summary>Written into every prompt so later plugin updates cannot change derivation for existing invoices.</summary>
public class ChainPaymentPromptDetails
{
    public string Factory { get; set; } = "";
    public ulong NetworkId { get; set; }
    public long Index { get; set; }
    public string? Contract { get; set; }
    public string? Currency { get; set; }
    public int? Divisibility { get; set; }
    public int? RealDivisibility { get; set; }
}

public class VaultPaymentData
{
    public string Address { get; set; } = "";
    public ulong NetworkId { get; set; }

    /// <summary>"native" or a token address; legacy payment data may still contain "ETH".</summary>
    public string Asset { get; set; } = AssetId.NativeKey;

    public string? PaymentMethodId { get; set; }
    public string? Currency { get; set; }
    public int? Divisibility { get; set; }
    public int? RealDivisibility { get; set; }

    public int Ordinal { get; set; }

    /// <summary>Credited amount in base units, as decimal string.</summary>
    public string Amount { get; set; } = "0";

    public string PreviousBalance { get; set; } = "0";
    public string BalanceAfter { get; set; } = "0";

    public long SeenBlock { get; set; }
    public string SeenBlockHash { get; set; } = "";
    public long LastBalanceBlock { get; set; }

    public string? TxHash { get; set; }
    public bool TxLookupDone { get; set; }

    [JsonIgnore]
    public BigInteger AmountUnits => BigInteger.Parse(Amount, CultureInfo.InvariantCulture);

    [JsonIgnore]
    public BigInteger PreviousBalanceUnits => BigInteger.Parse(PreviousBalance, CultureInfo.InvariantCulture);

    [JsonIgnore]
    public BigInteger BalanceAfterUnits => BigInteger.Parse(BalanceAfter, CultureInfo.InvariantCulture);
}

public static class PaymentIds
{
    public static string Create(AssetId asset, ulong networkId, string address, int ordinal) =>
        $"{asset.Key}:{networkId.ToString(CultureInfo.InvariantCulture)}:{address}:{ordinal.ToString(CultureInfo.InvariantCulture)}";
}
