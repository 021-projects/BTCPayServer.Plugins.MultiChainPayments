// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains;

public readonly record struct AssetId
{
    public const string NativeKey = "native";
    public const string LegacyNativeKey = "ETH";

    private AssetId(string? contractAddress) => ContractAddress = contractAddress;

    /// <summary>Canonical token contract address, or null for the chain's native asset.</summary>
    public string? ContractAddress { get; }
    public bool IsNative => ContractAddress is null;
    public string Key => ContractAddress ?? NativeKey;

    public static AssetId Native => default;

    public static AssetId FungibleToken(string address, IAddressCodec addressCodec)
    {
        if (!addressCodec.TryParse(address, out var canonical, out var error) || addressCodec.IsZero(canonical))
            throw new ArgumentException(error ?? "Token address must not be the zero address.", nameof(address));
        return new AssetId(canonical);
    }

    public static AssetId FromKey(string key, IAddressCodec addressCodec) =>
        string.Equals(key, NativeKey, StringComparison.Ordinal) ||
        string.Equals(key, LegacyNativeKey, StringComparison.OrdinalIgnoreCase)
            ? Native
            : FungibleToken(key, addressCodec);

    public override string ToString() => Key;
}
