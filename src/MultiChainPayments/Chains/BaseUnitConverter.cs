// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Numerics;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains;

public static class BaseUnitConverter
{
    /// <summary>
    /// Converts base units to an exact decimal. Fails (never rounds) when the value is negative, or when the
    /// mantissa does not fit into the 96 bits of System.Decimal.
    /// </summary>
    public static bool TryToDecimal(BigInteger units, int decimals, out decimal value)
    {
        value = 0;
        if (decimals is < 0 or > 28 || units.Sign < 0 || units > new BigInteger(decimal.MaxValue))
            return false;

        var bytes = units.ToByteArray(isUnsigned: true, isBigEndian: false);
        Span<byte> buffer = stackalloc byte[12];
        bytes.AsSpan().CopyTo(buffer);
        var low = BitConverter.ToInt32(buffer[..4]);
        var middle = BitConverter.ToInt32(buffer[4..8]);
        var high = BitConverter.ToInt32(buffer[8..12]);
        value = new decimal(low, middle, high, false, (byte)decimals);
        return true;
    }

    /// <summary>Converts a decimal amount to base units, rounding up so a payment link never asks for too little.</summary>
    public static BigInteger ToUnitsCeiling(decimal amount, int decimals)
    {
        if (amount < 0)
            throw new ArgumentOutOfRangeException(nameof(amount));
        if (decimals is < 0 or > 255)
            throw new ArgumentOutOfRangeException(nameof(decimals));

        var bits = decimal.GetBits(amount);
        var mantissa = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        var scale = (bits[3] >> 16) & 0xFF;
        var numerator = mantissa * BigInteger.Pow(10, decimals);
        var denominator = BigInteger.Pow(10, scale);
        var quotient = BigInteger.DivRem(numerator, denominator, out var remainder);
        return remainder.IsZero ? quotient : quotient + 1;
    }
}
