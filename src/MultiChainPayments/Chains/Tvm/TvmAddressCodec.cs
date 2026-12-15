// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains.Tvm;

public sealed class TvmAddressCodec : IHexAddressCodec
{
    private const byte AddressPrefix = 0x41;
    private const string Base58Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
    private const int PayloadLength = 21;
    private const int AddressLength = PayloadLength + 4;

    public string ZeroAddress => "T9yD14Nj9j7xAB4dbGeiX9h8unkKHxuWwb";
    public static TvmAddressCodec Instance { get; } = new();

    private TvmAddressCodec() { }

    public bool TryParse(string? input, out string canonical, out string? error)
    {
        canonical = "";
        error = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            error = "Address is required.";
            return false;
        }

        if (!TryDecodeAddress(input, out var decoded))
        {
            error = "Address must be a valid TRON Base58Check address.";
            return false;
        }

        canonical = Encode(decoded);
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

    public bool IsZero(string canonical) => string.Equals(canonical, ZeroAddress, StringComparison.Ordinal);

    public AccountKind ClassifyCode(string? code) =>
        string.IsNullOrWhiteSpace(code) || code is "0x" or "0X"
            ? AccountKind.Eoa
            : AccountKind.Contract;

    public bool HasCode(string? code) => ClassifyCode(code) != AccountKind.Eoa;

    public string ToHex(string address)
    {
        if (!TryDecodeAddress(address, out var decoded))
            throw new FormatException("Address must be a valid TRON Base58Check address.");
        return Convert.ToHexString(decoded.AsSpan(1, 20)).ToLowerInvariant();
    }

    public string FromHex(string hex)
    {
        hex = hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex[2..] : hex;
        if (hex.Length != 40 || !hex.All(Uri.IsHexDigit))
            throw new FormatException("Address must contain exactly 20 hexadecimal bytes.");

        var payload = new byte[PayloadLength];
        payload[0] = AddressPrefix;
        Convert.FromHexString(hex).CopyTo(payload, 1);
        return EncodeWithChecksum(payload);
    }

    private static bool TryDecodeAddress(string? input, out byte[] decoded)
    {
        decoded = [];
        var value = input?.Trim();
        if (value is not { Length: 34 } || value[0] != 'T' ||
            !TryDecode(value, out decoded) ||
            decoded.Length != AddressLength ||
            decoded[0] != AddressPrefix ||
            !HasValidChecksum(decoded))
            return false;

        return true;
    }

    private static bool TryDecode(string value, out byte[] decoded)
    {
        decoded = [];
        var number = BigInteger.Zero;
        foreach (var character in value)
        {
            var digit = Base58Alphabet.IndexOf(character);
            if (digit < 0)
                return false;
            number = number * 58 + digit;
        }

        var leadingZeros = value.TakeWhile(character => character == Base58Alphabet[0]).Count();
        var numberBytes = number.IsZero ? [] : number.ToByteArray(isUnsigned: true, isBigEndian: true);
        decoded = new byte[leadingZeros + numberBytes.Length];
        numberBytes.CopyTo(decoded, leadingZeros);
        return true;
    }

    private static string EncodeWithChecksum(byte[] payload)
    {
        var address = new byte[AddressLength];
        payload.CopyTo(address, 0);
        GetChecksum(payload).CopyTo(address, PayloadLength);
        return Encode(address);
    }

    private static bool HasValidChecksum(byte[] address)
    {
        var checksum = GetChecksum(address.AsSpan(0, PayloadLength));
        return CryptographicOperations.FixedTimeEquals(checksum, address.AsSpan(PayloadLength, 4));
    }

    private static byte[] GetChecksum(ReadOnlySpan<byte> payload)
    {
        var firstHash = SHA256.HashData(payload);
        var secondHash = SHA256.HashData(firstHash);
        return secondHash[..4];
    }

    private static string Encode(ReadOnlySpan<byte> bytes)
    {
        var leadingZeros = 0;
        while (leadingZeros < bytes.Length && bytes[leadingZeros] == 0)
            leadingZeros++;

        var number = new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
        var encoded = new char[bytes.Length * 2];
        var position = encoded.Length;
        while (number > BigInteger.Zero)
        {
            number = BigInteger.DivRem(number, 58, out var remainder);
            encoded[--position] = Base58Alphabet[(int)remainder];
        }

        return new string(Base58Alphabet[0], leadingZeros) + new string(encoded, position, encoded.Length - position);
    }
}
