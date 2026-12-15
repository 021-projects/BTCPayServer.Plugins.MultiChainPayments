// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains;

public enum ChainFamily
{
    Evm,
    Tvm
}

public readonly record struct ChainKey
{
    public ChainKey(string value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new ArgumentException("A chain key must contain only letters, digits, or hyphens.", nameof(value));

        Value = value.ToLowerInvariant();
    }

    public string Value { get; }
    public override string ToString() => Value;
}

public sealed record NativeAsset(
    string Code,
    string Name,
    string Symbol,
    int Decimals,
    int InvoiceDivisibility,
    string LogoDataUri,
    string? DefaultRateRule);

public sealed record ChainTiming(TimeSpan BlockTime, int DefaultConfirmations);

public sealed record ChainDescriptor(
    ChainKey Key,
    string DisplayName,
    ChainFamily Family,
    ulong NetworkId,
    NativeAsset Native,
    ChainTiming Timing,
    string ExplorerTxUrl,
    string NavigationKey,
    VaultDeployment DefaultDeployment,
    string? DefaultRpcUrl = null)
{
    public string LogoDataUri { get; init; } = Native.LogoDataUri;

    public string PaymentMethodIdFor(string code) =>
        $"{code}-{Key.Value.ToUpperInvariant()}";
}

public static class BuiltInChains
{
    public static ChainDescriptor Ethereum { get; } = new(
        new ChainKey("ethereum"),
        "Ethereum",
        ChainFamily.Evm,
        1,
        new NativeAsset(
            "ETH",
            "Ethereum",
            "Ξ",
            18,
            8,
            "data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 32 32'%3E%3Ccircle cx='16' cy='16' r='16' fill='%23627eea'/%3E" +
            "%3Cpath fill='%23fff' fill-opacity='.6' d='M16.5 4v8.87l7.5 3.35z'/%3E%3Cpath fill='%23fff' d='M16.5 4 9 16.22l7.5-3.35z'/%3E" +
            "%3Cpath fill='%23fff' fill-opacity='.6' d='M16.5 21.97v6.03L24 17.62z'/%3E%3Cpath fill='%23fff' d='M16.5 28v-6.03L9 17.62z'/%3E" +
            "%3Cpath fill='%23fff' fill-opacity='.2' d='m16.5 20.57 7.5-4.35-7.5-3.35z'/%3E%3Cpath fill='%23fff' fill-opacity='.6' d='m9 16.22 7.5 4.35v-7.7z'/%3E%3C/svg%3E",
            ""),
        new ChainTiming(TimeSpan.FromSeconds(12), 14),
        "https://etherscan.io/tx/{0}",
        "MultiChainPaymentsEthereum",
        new VaultDeployment("0x9673ed25fc5f310c1b983f453d7271c921985023", "0xc68e5c9640eb5e404736f0c12ae4b355469b36a0196044fdc69be91013bfddc9"),
        "https://eth.drpc.org");

    public static ChainDescriptor Bsc { get; } = new(
        new ChainKey("bsc"),
        "BNB Smart Chain",
        ChainFamily.Evm,
        56,
        new NativeAsset(
            "BNB",
            "BNB",
            "BNB",
            18,
            8,
            "data:image/svg+xml,%3Csvg%20xmlns%3D%22http%3A%2F%2Fwww.w3.org%2F2000%2Fsvg%22%20viewBox%3D%220%200%202496%202496%22%20xml%3Aspace%3D%22preserve%22%3E%3Cpath%20style%3D%22fill-rule%3Aevenodd%3Bclip-rule%3Aevenodd%3Bfill%3A%23f0b90b%22%20d%3D%22M1248%200c689.3%200%201248%20558.7%201248%201248s-558.7%201248-1248%201248S0%201937.3%200%201248%20558.7%200%201248%200%22%2F%3E%3Cpath%20style%3D%22fill%3A%23fff%22%20d%3D%22m685.9%201248%20.9%20330%20280.4%20165v193.2l-444.5-260.7v-524zm0-330v192.3l-163.3-96.6V821.4l163.3-96.6L850%20821.4zm398.4-96.6%20163.3-96.6%20164.1%2096.6-164.1%2096.6z%22%2F%3E%3Cpath%20style%3D%22fill%3A%23fff%22%20d%3D%22M803.9%201509.6v-193.2l163.3%2096.6v192.3zm280.4%20302.6%20163.3%2096.6%20164.1-96.6v192.3l-164.1%2096.6-163.3-96.6zm561.6-990.8%20163.3-96.6%20164.1%2096.6v192.3l-164.1%2096.6V918zm163.3%20756.6.9-330%20163.3-96.6v524l-444.5%20260.7v-193.2z%22%2F%3E%3Cpath%20style%3D%22fill%3A%23fff%22%20d%3D%22m1692.1%201509.6-163.3%2095.7V1413l163.3-96.6z%22%2F%3E%3Cpath%20style%3D%22fill%3A%23fff%22%20d%3D%22m1692.1%20986.4.9%20193.2-281.2%20165v330.8l-163.3%2095.7-163.3-95.7v-330.8l-281.2-165V986.4l164-96.6%20279.5%20165.8%20281.2-165.8%20164.1%2096.6zM803.9%20656.5l443.7-261.6%20444.5%20261.6-163.3%2096.6-281.2-165.8-280.4%20165.8z%22%2F%3E%3Cscript%2F%3E%3C%2Fsvg%3E",
            "BNB_X = binance(BNB_X)"),
        new ChainTiming(TimeSpan.FromSeconds(3), 15),
        "https://bscscan.com/tx/{0}",
        "MultiChainPaymentsBsc",
        Ethereum.DefaultDeployment,
        "https://xrpc.cl/bsc");

    public static ChainDescriptor Tron { get; } = new(
        new ChainKey("tron"),
        "TRON",
        ChainFamily.Tvm,
        728126428,
        new NativeAsset(
            "TRX",
            "TRON",
            "TRX",
            6,
            6,
            "data:image/svg+xml,%3Csvg%20xmlns%3D%22http%3A%2F%2Fwww.w3.org%2F2000%2Fsvg%22%20fill%3D%22none%22%20viewBox%3D%220%200%2016%2016%22%3E%3Cpath%20fill%3D%22%23ef0027%22%20d%3D%22M8%2016A8%208%200%201%200%208%200a8%208%200%200%200%200%2016%22%2F%3E%3Cpath%20fill%3D%22%23fff%22%20d%3D%22M10.966%204.957%203.75%203.629l3.798%209.556%205.291-6.447zm-.116.585%201.104%201.05-3.019.546zM8.279%207.028%205.097%204.39l5.201.957zm-.226.467-.52%204.29-2.797-7.041zm.48.228%203.343-.605-3.835%204.671z%22%2F%3E%3C%2Fsvg%3E",
            null),
        new ChainTiming(TimeSpan.FromSeconds(3), 20),
        "https://tronscan.org/#/transaction/{0}",
        "MultiChainPaymentsTron",
        new VaultDeployment("TNUqz8GcwXLmKmjAvnErzDQN9WoMppDRRv", "0xc70fdb01193bcfd91332e472d0a602419d97d496fb97d00e0991437a8b7f12b8"),
        "https://api.trongrid.io/jsonrpc");

    public static ChainDescriptor Base { get; } = new(
        new ChainKey("base"),
        "Base",
        ChainFamily.Evm,
        8453,
        Ethereum.Native,
        new ChainTiming(TimeSpan.FromSeconds(3), 10),
        "https://basescan.org/tx/{0}",
        "MultiChainPaymentsBase",
        Ethereum.DefaultDeployment,
        "https://base-rpc.publicnode.com")
        {
            LogoDataUri = "data:image/svg+xml,%3Csvg%20viewBox%3D%220%200%20249%20249%22%20fill%3D%22none%22%20xmlns%3D%22http%3A%2F%2Fwww.w3.org%2F2000%2Fsvg%22%3E%3Cpath%20d%3D%22M0%2019.671C0%2012.933%200%209.564%201.27%206.973A12.45%2012.45%200%200%201%206.973%201.27C9.564%200%2012.933%200%2019.67%200h209.658c6.738%200%2010.107%200%2012.698%201.27a12.45%2012.45%200%200%201%205.703%205.703C249%209.564%20249%2012.933%20249%2019.67v209.658c0%206.738%200%2010.107-1.27%2012.698a12.45%2012.45%200%200%201-5.703%205.703c-2.591%201.27-5.96%201.27-12.698%201.27H19.671c-6.738%200-10.107%200-12.698-1.27a12.45%2012.45%200%200%201-5.703-5.703C0%20239.436%200%20236.067%200%20229.329z%22%20fill%3D%22%2300f%22%2F%3E%3C%2Fsvg%3E"
        };

    public static ChainDescriptor Polygon { get; } = new(
        new ChainKey("polygon"),
        "Polygon",
        ChainFamily.Evm,
        137,
        new NativeAsset(
            "POL",
            "POL",
            "POL",
            18,
            8,
            "data:image/svg+xml,%3Csvg%20viewBox%3D%220%200%20360%20360%22%20fill%3D%22none%22%20xmlns%3D%22http%3A%2F%2Fwww.w3.org%2F2000%2Fsvg%22%3E%3Crect%20width%3D%22360%22%20height%3D%22360%22%20rx%3D%22180%22%20fill%3D%22%236c00f6%22%2F%3E%3Cpath%20d%3D%22m218.804%2099.582-50.232%2028.85v90.041l-27.716%2016.066-27.886-16.079v-32.147l27.886-15.923%2017.93%2010.398v-26.009l-18.087-10.268-50.22%2029.176v57.712l50.39%2029.019%2050.219-29.019v-90.028l27.886-16.08%2027.872%2016.08v32.003l-27.872%2016.223-18.087-10.49v25.879l17.917%2010.333%2050.715-28.849v-58.038z%22%20fill%3D%22%23fff%22%2F%3E%3C%2Fsvg%3E",
            "POL_X = binance(POL_X);\nPOL_USD = binance(POL_USDT);"),
        new ChainTiming(TimeSpan.FromSeconds(3), 64),
        "https://polygonscan.com/tx/{0}",
        "MultiChainPaymentsPolygon",
        Ethereum.DefaultDeployment,
        "https://polygon-bor-rpc.publicnode.com");

    public static ChainDescriptor Avalanche { get; } = new(
        new ChainKey("avalanche"),
        "Avalanche",
        ChainFamily.Evm,
        43114,
        new NativeAsset(
            "AVAX",
            "Avalanche",
            "AVAX",
            18,
            8,
            "data:image/svg+xml,%3Csvg%20viewBox%3D%220%200%201503%201504%22%20fill%3D%22none%22%20xmlns%3D%22http%3A%2F%2Fwww.w3.org%2F2000%2Fsvg%22%3E%3Cpath%20fill%3D%22%23fff%22%20d%3D%22M287%20258h928v844H287z%22%2F%3E%3Cpath%20fill-rule%3D%22evenodd%22%20clip-rule%3D%22evenodd%22%20d%3D%22M1502.5%20752c0%20414.77-336.23%20751-751%20751-414.766%200-751-336.23-751-751C.5%20337.234%20336.734%201%20751.5%201c414.77%200%20751%20336.234%20751%20751m-963.812%20298.86H392.94c-30.626%200-45.754%200-54.978-5.9-9.963-6.46-16.051-17.16-16.789-28.97-.554-10.88%207.011-24.168%2022.139-50.735l359.87-634.32c15.313-26.936%2023.061-40.404%2032.839-45.385%2010.516-5.35%2023.062-5.35%2033.578%200%209.778%204.981%2017.527%2018.449%2032.839%2045.385l73.982%20129.144.377.659c16.539%2028.897%2024.926%2043.551%2028.588%2058.931a109.56%20109.56%200%200%201%200%2051.289c-3.69%2015.497-11.992%2030.257-28.781%2059.591L687.573%20964.702l-.489.856c-16.648%2029.135-25.085%2043.902-36.778%2055.042-12.73%2012.18-28.043%2021.03-44.832%2026.02-15.313%204.24-32.47%204.24-66.786%204.24m368.062%200h208.84c30.81%200%2046.31%200%2055.54-6.08%209.96-6.46%2016.23-17.35%2016.79-29.15.53-10.53-6.87-23.3-21.37-48.323-.5-.852-1-1.719-1.51-2.601L1060.43%20785.75l-1.19-2.015c-14.7-24.858-22.12-37.411-31.65-42.263a36.73%2036.73%200%200%200-33.391%200c-9.594%204.981-17.342%2018.08-32.655%2044.462L857.306%20964.891l-.357.616c-15.259%2026.34-22.885%2039.503-22.335%2050.303.738%2011.81%206.826%2022.69%2016.788%2029.15%209.041%205.9%2024.538%205.9%2055.348%205.9%22%20fill%3D%22%23e84142%22%2F%3E%3C%2Fsvg%3E",
            null),
        new ChainTiming(TimeSpan.FromSeconds(3), 1),
        "https://snowtrace.io/tx/{0}",
        "MultiChainPaymentsAvalanche",
        Ethereum.DefaultDeployment,
        "https://api.avax.network/ext/bc/C/rpc");

    public static IReadOnlyCollection<ChainDescriptor> All { get; } =
        Array.AsReadOnly(new[] { Ethereum, Bsc, Tron, Polygon, Base, Avalanche });
}
