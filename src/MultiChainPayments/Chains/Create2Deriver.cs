// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using Nethereum.Util;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains;

public sealed class Create2Deriver(byte prefixByte, IHexAddressCodec addressCodec) : IVaultAddressDeriver
{
    public string Predict(VaultDeployment deployment, string wallet, long index) =>
        Predict(
            SolidityAbi.FromHex(addressCodec.ToHex(wallet)),
            index,
            SolidityAbi.FromHex(addressCodec.ToHex(Require(deployment.Factory, nameof(deployment.Factory)))),
            SolidityAbi.FromHex(Require(deployment.InitCodeHash, nameof(deployment.InitCodeHash))));

    public IReadOnlyList<string> PredictRange(VaultDeployment deployment, string wallet, long from, int count)
    {
        if (count < 0)
            throw new ArgumentOutOfRangeException(nameof(count));
        var receiver = SolidityAbi.FromHex(addressCodec.ToHex(wallet));
        var factory = SolidityAbi.FromHex(addressCodec.ToHex(Require(deployment.Factory, nameof(deployment.Factory))));
        var initCodeHash = SolidityAbi.FromHex(Require(deployment.InitCodeHash, nameof(deployment.InitCodeHash)));
        ValidateLengths(receiver, factory, initCodeHash);

        var result = new string[count];
        for (var i = 0; i < count; i++)
            result[i] = Predict(receiver, checked(from + i), factory, initCodeHash);
        return result;
    }

    private string Predict(byte[] receiver, long index, byte[] factory, byte[] initCodeHash)
    {
        if (index < 0)
            throw new ArgumentOutOfRangeException(nameof(index));
        ValidateLengths(receiver, factory, initCodeHash);

        var buffer = new byte[1 + 20 + 32 + 32];
        buffer[0] = prefixByte;
        factory.CopyTo(buffer, 1);
        receiver.CopyTo(buffer, 21);
        for (var i = 0; i < 8; i++)
            buffer[52 - i] = (byte)((ulong)index >> (8 * i));
        initCodeHash.CopyTo(buffer, 53);

        var hash = Sha3Keccack.Current.CalculateHash(buffer);
        return addressCodec.FromHex(Convert.ToHexString(hash.AsSpan(12)));
    }

    private static void ValidateLengths(byte[] receiver, byte[] factory, byte[] initCodeHash)
    {
        if (receiver.Length != 20)
            throw new ArgumentException("Receiver address must be 20 bytes.", nameof(receiver));
        if (factory.Length != 20)
            throw new ArgumentException("Factory address must be 20 bytes.", nameof(factory));
        if (initCodeHash.Length != 32)
            throw new ArgumentException("Init-code hash must be 32 bytes.", nameof(initCodeHash));
    }

    private static string Require(string? value, string name) =>
        !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"Vault deployment value '{name}' is not configured.");
}
