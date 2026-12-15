// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Nethereum.Util;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains.Common;

/// <summary>Minimal Solidity ABI codec for the contract calls used by MultiChainPayments.</summary>
public static class SolidityAbi
{
    public static byte[] Selector(string signature) =>
        Sha3Keccack.Current.CalculateHash(Encoding.UTF8.GetBytes(signature))[..4];

    public static byte[] Word(BigInteger value)
    {
        if (value.Sign < 0)
            throw new ArgumentOutOfRangeException(nameof(value));
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length > 32)
            throw new OverflowException("Value does not fit into 256 bits.");
        var word = new byte[32];
        bytes.CopyTo(word, 32 - bytes.Length);
        return word;
    }

    public static byte[] Word(string address)
    {
        var normalized = address.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? address[2..].ToLowerInvariant()
            : address.ToLowerInvariant();
        var raw = FromHex("0x" + normalized);
        if (raw.Length != 20)
            throw new ArgumentException("Not an address.", nameof(address));
        var word = new byte[32];
        raw.CopyTo(word, 12);
        return word;
    }

    public static byte[] Word(bool value) => Word(value ? BigInteger.One : BigInteger.Zero);
    public static byte[] Concat(params byte[][] parts) => parts.SelectMany(part => part).ToArray();
    public static byte[] Call(string signature, params byte[][] words) => Concat([Selector(signature), .. words]);

    public static byte[] FromHex(string hex)
    {
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            hex = hex[2..];
        if (hex.Length % 2 != 0)
            throw new FormatException("Odd-length hex string.");
        return Convert.FromHexString(hex);
    }

    public static string ToHex(byte[] bytes) => "0x" + Convert.ToHexString(bytes).ToLowerInvariant();

    public static BigInteger ReadUint(byte[] data, int offset)
    {
        if (offset < 0 || offset + 32 > data.Length)
            throw new FormatException("ABI data too short.");
        return new BigInteger(data.AsSpan(offset, 32), isUnsigned: true, isBigEndian: true);
    }

    public static int ReadInt(byte[] data, int offset)
    {
        var value = ReadUint(data, offset);
        if (value > int.MaxValue)
            throw new FormatException("ABI offset or length out of range.");
        return (int)value;
    }

    public static string ReadAddress(byte[] data, int offset)
    {
        if (offset < 0 || offset + 32 > data.Length)
            throw new FormatException("ABI data too short.");
        return "0x" + Convert.ToHexString(data.AsSpan(offset + 12, 20)).ToLowerInvariant();
    }

    public static BigInteger DecodeUint(string hex) => ReadUint(FromHex(hex), 0);

    public static byte[] EncodeBytes(byte[] data)
    {
        var padded = (data.Length + 31) / 32 * 32;
        var buffer = new byte[32 + padded];
        Word(data.Length).CopyTo(buffer, 0);
        data.CopyTo(buffer, 32);
        return buffer;
    }
}
