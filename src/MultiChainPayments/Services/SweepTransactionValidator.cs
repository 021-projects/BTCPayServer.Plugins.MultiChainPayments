// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public interface ISweepTransactionValidator
{
    bool TryValidate(
        IAddressCodec addresses,
        string? factory,
        string? wallet,
        TransactionInfo transaction,
        out string sender);
}

public sealed class SweepTransactionValidator : ISweepTransactionValidator
{
    private static readonly string SweepSelector =
        "0x" + Convert.ToHexString(SolidityAbi.Selector("sweep(uint96[],address[],uint256[][])"));
    private static readonly string SweepToSelector =
        "0x" + Convert.ToHexString(SolidityAbi.Selector("sweepTo(address,uint96[],address[],uint256[][])"));
    private const string RedeemDelegationsSelector = "0xcef6d209";
    private const string ExecuteSelector = "0xe9ae5c53";

    public bool TryValidate(
        IAddressCodec addresses,
        string? factory,
        string? wallet,
        TransactionInfo transaction,
        out string sender)
    {
        sender = "";
        if (!TryParseWallet(addresses, factory, out var expectedFactory) ||
            !TryParseWallet(addresses, wallet, out var expectedSender) ||
            transaction.Input is not { } input)
            return false;

        if (input.StartsWith(RedeemDelegationsSelector, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var (delegators, calls) = DecodeRedeemDelegations(input);
                if (delegators.Count == 0 ||
                    delegators.Any(delegator =>
                        !TryParseWallet(addresses, delegator, out var parsed) ||
                        !string.Equals(expectedSender, parsed, StringComparison.OrdinalIgnoreCase)) ||
                    !AreSweepCalls(addresses, expectedFactory, calls))
                    return false;

                sender = expectedSender;
                return true;
            }
            catch (Exception exception) when (
                exception is FormatException or OverflowException or ArgumentException)
            {
                return false;
            }
        }

        if (input.StartsWith(ExecuteSelector, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var calls = DecodeExecute(input);
                if (!TryParseWallet(addresses, transaction.From, out var transactionSender) ||
                    !string.Equals(expectedSender, transactionSender, StringComparison.OrdinalIgnoreCase) ||
                    !AreSweepCalls(addresses, expectedFactory, calls))
                    return false;

                sender = transactionSender;
                return true;
            }
            catch (Exception exception) when (
                exception is FormatException or OverflowException or ArgumentException)
            {
                return false;
            }
        }

        if (!TryParseWallet(addresses, transaction.To, out var recipient) ||
            !string.Equals(expectedFactory, recipient, StringComparison.OrdinalIgnoreCase) ||
            !TryParseWallet(addresses, transaction.From, out sender) ||
            !string.Equals(expectedSender, sender, StringComparison.OrdinalIgnoreCase) ||
            !IsSweepSelector(input))
        {
            sender = "";
            return false;
        }

        return true;
    }

    private static bool IsSweepSelector(string input) =>
        input.StartsWith(SweepSelector, StringComparison.OrdinalIgnoreCase) ||
        input.StartsWith(SweepToSelector, StringComparison.OrdinalIgnoreCase);

    private static bool AreSweepCalls(
        IAddressCodec addresses,
        string expectedFactory,
        IReadOnlyList<SweepCall> calls) =>
        calls.Count != 0 && calls.All(call =>
            TryParseWallet(addresses, call.Target, out var target) &&
            string.Equals(expectedFactory, target, StringComparison.OrdinalIgnoreCase) &&
            call.Selector is { } selector && IsSweepSelector(selector));

    private static (IReadOnlyList<string> Delegators, IReadOnlyList<SweepCall> Calls)
        DecodeRedeemDelegations(string input)
    {
        var data = SolidityAbi.FromHex(input[10..]);
        var permissionContexts = ReadBytesArray(data, ReadOffset(data, 0, 0));
        var modes = ReadUintArray(data, ReadOffset(data, 0, 32));
        var executionCallDatas = ReadBytesArray(data, ReadOffset(data, 0, 64));
        if (permissionContexts.Count == 0 ||
            permissionContexts.Count != modes.Count ||
            permissionContexts.Count != executionCallDatas.Count)
            throw new FormatException("Delegation call arrays have different lengths.");

        var delegators = new List<string>();
        var calls = new List<SweepCall>();
        for (var i = 0; i < permissionContexts.Count; i++)
        {
            delegators.AddRange(ReadDelegators(permissionContexts[i]));
            calls.AddRange(DecodeExecutionCallData(
                executionCallDatas[i], modes[i][0]));
        }

        return (delegators, calls);
    }

    private static IReadOnlyList<SweepCall> DecodeExecute(string input)
    {
        var data = SolidityAbi.FromHex(input[10..]);
        EnsureRange(data, 0, 64);
        var callType = data[0];
        var executionCallData = ReadBytes(data, ReadOffset(data, 0, 32));
        return DecodeExecutionCallData(executionCallData, callType);
    }

    private static IReadOnlyList<SweepCall> DecodeExecutionCallData(byte[] data, byte callType)
    {
        if (callType == 0)
        {
            EnsureRange(data, 0, 52);
            var target = "0x" + Convert.ToHexString(data.AsSpan(0, 20)).ToLowerInvariant();
            var selector = data.Length >= 56
                ? "0x" + Convert.ToHexString(data.AsSpan(52, 4)).ToLowerInvariant()
                : null;
            return [new SweepCall(target, selector)];
        }

        if (callType != 1)
            throw new FormatException("Unsupported execution call type.");

        var array = ReadArray(data, ReadOffset(data, 0, 0));
        var calls = new List<SweepCall>(array.Count);
        for (var i = 0; i < array.Count; i++)
        {
            var tupleSlot = checked(array.ElementsOffset + i * 32);
            var tuple = ReadOffset(data, array.ElementsOffset, tupleSlot);
            EnsureRange(data, tuple, 96);
            var target = SolidityAbi.ReadAddress(data, tuple);
            var callData = ReadBytes(data, ReadOffset(data, tuple, checked(tuple + 64)));
            var selector = callData.Length >= 4
                ? "0x" + Convert.ToHexString(callData.AsSpan(0, 4)).ToLowerInvariant()
                : null;
            calls.Add(new SweepCall(target, selector));
        }

        return calls;
    }

    private static IReadOnlyList<string> ReadDelegators(byte[] data)
    {
        var array = ReadArray(data, ReadOffset(data, 0, 0));
        var delegators = new List<string>(array.Count);
        for (var i = 0; i < array.Count; i++)
        {
            var tupleSlot = checked(array.ElementsOffset + i * 32);
            var tuple = ReadOffset(data, array.ElementsOffset, tupleSlot);
            EnsureRange(data, tuple, 192);
            delegators.Add(SolidityAbi.ReadAddress(data, checked(tuple + 32)));

            var caveats = ReadArray(data, ReadOffset(data, tuple, checked(tuple + 96)));
            for (var j = 0; j < caveats.Count; j++)
            {
                var caveatSlot = checked(caveats.ElementsOffset + j * 32);
                var caveat = ReadOffset(data, caveats.ElementsOffset, caveatSlot);
                EnsureRange(data, caveat, 96);
                _ = SolidityAbi.ReadAddress(data, caveat);
                _ = ReadBytes(data, ReadOffset(data, caveat, checked(caveat + 32)));
                _ = ReadBytes(data, ReadOffset(data, caveat, checked(caveat + 64)));
            }

            _ = ReadBytes(data, ReadOffset(data, tuple, checked(tuple + 160)));
        }

        return delegators;
    }

    private static IReadOnlyList<byte[]> ReadBytesArray(byte[] data, int offset)
    {
        var array = ReadArray(data, offset);
        var items = new List<byte[]>(array.Count);
        for (var i = 0; i < array.Count; i++)
        {
            var itemSlot = checked(array.ElementsOffset + i * 32);
            items.Add(ReadBytes(data, ReadOffset(data, array.ElementsOffset, itemSlot)));
        }
        return items;
    }

    private static IReadOnlyList<byte[]> ReadUintArray(byte[] data, int offset)
    {
        var array = ReadArray(data, offset);
        var items = new List<byte[]>(array.Count);
        for (var i = 0; i < array.Count; i++)
        {
            var itemOffset = checked(array.ElementsOffset + i * 32);
            EnsureRange(data, itemOffset, 32);
            items.Add(data.AsSpan(itemOffset, 32).ToArray());
        }

        return items;
    }

    private static (int Count, int ElementsOffset) ReadArray(byte[] data, int offset)
    {
        var count = SolidityAbi.ReadInt(data, offset);
        var elementsOffset = checked(offset + 32);
        if (count > (data.Length - elementsOffset) / 32)
            throw new FormatException("ABI array data is too short.");
        return (count, elementsOffset);
    }

    private static int ReadOffset(byte[] data, int baseOffset, int slotOffset)
    {
        var relativeOffset = SolidityAbi.ReadInt(data, slotOffset);
        if (relativeOffset % 32 != 0)
            throw new FormatException("ABI offset is not word-aligned.");
        return checked(baseOffset + relativeOffset);
    }

    private static byte[] ReadBytes(byte[] data, int offset)
    {
        var length = SolidityAbi.ReadInt(data, offset);
        var start = checked(offset + 32);
        EnsureRange(data, start, length);
        return data.AsSpan(start, length).ToArray();
    }

    private static void EnsureRange(byte[] data, int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > data.Length - length)
            throw new FormatException("ABI data is too short.");
    }

    private readonly record struct SweepCall(string Target, string? Selector);

    private static bool TryParseWallet(IAddressCodec addresses, string? input, out string canonical)
    {
        if (addresses.TryParseWallet(input, out canonical, out _))
            return true;

        if (addresses is IHexAddressCodec hexAddresses &&
            EvmAddressCodec.Instance.TryParseWallet(input, out var evmAddress, out _))
        {
            canonical = hexAddresses.FromHex(EvmAddressCodec.Instance.ToHex(evmAddress));
            return true;
        }

        canonical = "";
        return false;
    }
}
