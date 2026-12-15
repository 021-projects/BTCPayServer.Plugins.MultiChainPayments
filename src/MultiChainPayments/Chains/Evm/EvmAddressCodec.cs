// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Linq;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using Nethereum.Util;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;

public sealed class EvmAddressCodec : IHexAddressCodec
{
    public string ZeroAddress => "0x0000000000000000000000000000000000000000";
    public static EvmAddressCodec Instance { get; } = new();

    public bool TryParse(string? input, out string canonical, out string? error)
    {
        canonical = "";
        error = null;
        var value = input?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            error = "Address is required.";
            return false;
        }

        if (value.Length != 42 || value[0] != '0' || (value[1] != 'x' && value[1] != 'X') ||
            !value.Skip(2).All(Uri.IsHexDigit))
        {
            error = "Address must be 0x followed by 40 hex characters.";
            return false;
        }

        var body = value[2..];
        var mixedCase = body.Any(char.IsLower) && body.Any(char.IsUpper);
        if (mixedCase && !AddressUtil.Current.IsChecksumAddress("0x" + body))
        {
            error = "Address has an invalid EIP-55 checksum.";
            return false;
        }

        canonical = "0x" + body.ToLowerInvariant();
        return true;
    }

    public bool TryParseWallet(string? input, out string canonical, out string? error)
    {
        if (!TryParse(input, out canonical, out error))
            return false;
        if (IsZero(canonical))
        {
            error = "The zero address cannot be used as a wallet.";
            return false;
        }

        return true;
    }

    public bool IsZero(string canonical) =>
        string.Equals(canonical, ZeroAddress, StringComparison.OrdinalIgnoreCase);

    public AccountKind ClassifyCode(string? code)
    {
        if (string.IsNullOrEmpty(code) || code is "0x" or "0X")
            return AccountKind.Eoa;
        var value = code.ToLowerInvariant();
        if (value.StartsWith("0xef0100", StringComparison.Ordinal) && value.Length == 2 + 23 * 2)
            return AccountKind.Delegated;
        return AccountKind.Contract;
    }

    public bool HasCode(string? code) => ClassifyCode(code) != AccountKind.Eoa;

    public string ToHex(string address)
    {
        if (!TryParse(address, out var canonical, out var error))
            throw new FormatException(error);
        return canonical[2..];
    }

    public string FromHex(string hex)
    {
        hex = hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex[2..] : hex;
        if (hex.Length != 40 || !hex.All(Uri.IsHexDigit))
            throw new FormatException("Address must contain exactly 20 hexadecimal bytes.");
        return "0x" + hex.ToLowerInvariant();
    }
}
