// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;

namespace BTCPayServer.Plugins.MultiChainPayments.Rpc;

public sealed record CallRequest(string Target, byte[] Data);

public sealed record CallResult(bool Success, byte[] Data);
public sealed record BalanceRequest(string Address, AssetId Asset);
public sealed record BalanceResult(bool Success, BigInteger Value, string? ErrorData = null);

public interface IMulticall3
{
    /// <summary>aggregate3 with allowFailure = true; falls back to a JSON-RPC batch when Multicall3 is not deployed.</summary>
    Task<IReadOnlyList<CallResult>> Aggregate3(IReadOnlyList<CallRequest> calls, BlockTag block = default, CancellationToken ct = default);
    Task<AggregateObservation> Aggregate3WithBlockNumber(
        IReadOnlyList<CallRequest> calls,
        CancellationToken ct = default);
}

public sealed record AggregateObservation(IReadOnlyList<CallResult> Results, long BlockNumber);

public sealed class Multicall3(
    IEvmRpcClient rpc,
    int chunkSize = Multicall3.DefaultChunkSize,
    string address = Multicall3.Address) : IMulticall3
{
    public const string Address = "0xca11bde05977b3631167028862be2a173976ca11";
    public const int DefaultChunkSize = 200;

    public string ContractAddress { get; } = address;
    private static readonly byte[] Aggregate3Selector = SolidityAbi.Selector("aggregate3((address,bool,bytes)[])");
    private bool? _deployed;

    public async Task<IReadOnlyList<CallResult>> Aggregate3(IReadOnlyList<CallRequest> calls, BlockTag block = default, CancellationToken ct = default)
    {
        if (calls.Count == 0)
            return [];
        if (!await IsAvailable(ct))
            return await Fallback(calls, block, ct);

        var results = new List<CallResult>(calls.Count);
        foreach (var chunk in calls.Chunk(chunkSize))
        {
            var output = await rpc.Call(ContractAddress, EncodeAggregate3(chunk), block, ct);
            results.AddRange(DecodeAggregate3(output, chunk.Length));
        }

        return results;
    }

    public async Task<AggregateObservation> Aggregate3WithBlockNumber(
        IReadOnlyList<CallRequest> calls,
        CancellationToken ct = default)
    {
        if (calls.Count == 0)
            return new AggregateObservation([], await rpc.BlockNumber(ct));
        if (calls.Count + 1 > chunkSize)
            throw new ArgumentOutOfRangeException(nameof(calls), "The balance batch exceeds the Multicall3 chunk size.");

        if (!await IsAvailable(ct))
        {
            var before = await rpc.BlockNumber(ct);
            var results = await Fallback(calls, BlockTag.Latest, ct);
            var after = await rpc.BlockNumber(ct);
            if (before != after)
                throw new ChainRpcException("The chain head changed during a fallback balance batch.", transient: true);
            return new AggregateObservation(results, after);
        }

        var callsWithPosition = calls.Append(new CallRequest(ContractAddress, SolidityAbi.Selector("getBlockNumber()")))
            .ToArray();
        var output = await rpc.Call(ContractAddress, EncodeAggregate3(callsWithPosition), BlockTag.Latest, ct);
        var aggregate = DecodeAggregate3(output, callsWithPosition.Length);
        var blockNumberResult = aggregate[^1];
        if (!blockNumberResult.Success || blockNumberResult.Data.Length < 32)
            throw new ChainRpcException("Multicall3 did not return a block number for the balance batch.");
        var blockNumber = SolidityAbi.ReadUint(blockNumberResult.Data, 0);
        if (blockNumber > long.MaxValue)
            throw new ChainRpcException("Block number out of range.");
        return new AggregateObservation(aggregate.Take(calls.Count).ToArray(), (long)blockNumber);
    }

    public async Task<bool> IsAvailable(CancellationToken ct = default)
    {
        if (_deployed is { } known)
            return known;
        var code = await rpc.GetCode(ContractAddress, BlockTag.Latest, ct);
        // A historical block before the deployment would also lack it; that is handled by Call failing and is
        // not cached as "missing".
        _deployed = EvmAddressCodec.Instance.HasCode(code);
        return _deployed.Value;
    }

    private async Task<IReadOnlyList<CallResult>> Fallback(IReadOnlyList<CallRequest> calls, BlockTag block, CancellationToken ct)
    {
        return await rpc.CallBatch(calls, block, ct);
    }

    internal static byte[] EncodeAggregate3(IReadOnlyList<CallRequest> calls)
    {
        // Layout: selector | offset(0x20) | n | offsets[n] | element[n]; each element is (address, bool, bytes).
        var elements = calls.Select(c => SolidityAbi.Concat(
            SolidityAbi.Word(c.Target), SolidityAbi.Word(true), SolidityAbi.Word(0x60), SolidityAbi.EncodeBytes(c.Data))).ToList();
        var offsets = new List<byte[]>();
        var cursor = calls.Count * 32;
        foreach (var e in elements)
        {
            offsets.Add(SolidityAbi.Word(cursor));
            cursor += e.Length;
        }

        return SolidityAbi.Concat(Aggregate3Selector, SolidityAbi.Word(0x20), SolidityAbi.Word(calls.Count), SolidityAbi.Concat([.. offsets]), SolidityAbi.Concat([.. elements]));
    }

    internal static IReadOnlyList<CallResult> DecodeAggregate3(string hex, int expected)
    {
        try
        {
            var data = SolidityAbi.FromHex(hex);
            var arrayStart = SolidityAbi.ReadInt(data, 0);
            var count = SolidityAbi.ReadInt(data, arrayStart);
            if (count != expected)
                throw new ChainRpcException("Multicall3 returned an unexpected number of results.");
            var baseOffset = arrayStart + 32;
            var results = new List<CallResult>(count);
            for (var i = 0; i < count; i++)
            {
                var elementStart = baseOffset + SolidityAbi.ReadInt(data, baseOffset + i * 32);
                var success = SolidityAbi.ReadUint(data, elementStart) != 0;
                var bytesStart = elementStart + SolidityAbi.ReadInt(data, elementStart + 32);
                var len = SolidityAbi.ReadInt(data, bytesStart);
                if (bytesStart + 32 + len > data.Length)
                    throw new ChainRpcException("Multicall3 result is truncated.");
                results.Add(new CallResult(success, data.AsSpan(bytesStart + 32, len).ToArray()));
            }

            return results;
        }
        catch (FormatException exception)
        {
            throw new ChainRpcException("Multicall3 returned malformed ABI data.", inner: exception);
        }
    }
}

/// <summary>Balance and code reads on top of Multicall3 / JSON-RPC batches.</summary>
public interface IChainReader
{
    int MaxBatch { get; }
    Task<IReadOnlyList<BalanceResult>> GetBalanceResults(IReadOnlyList<BalanceRequest> requests, CancellationToken ct = default);
    Task<Observation> ObserveBalances(IReadOnlyList<BalanceRequest> requests, CancellationToken ct = default);
    Task<IReadOnlyList<string>> GetCodes(IReadOnlyList<string> addresses, CancellationToken ct = default);
}

public sealed class ChainReader(
    IEvmRpcClient rpc,
    IMulticall3 multicall,
    string nativeBalanceTarget = Multicall3.Address,
    int maxBatch = Multicall3.DefaultChunkSize) : IChainReader
{
    private static readonly byte[] GetEthBalanceSelector = SolidityAbi.Selector("getEthBalance(address)");
    private static readonly byte[] BalanceOfSelector = SolidityAbi.Selector("balanceOf(address)");
    public int MaxBatch { get; } = Math.Max(1, maxBatch - 1);

    public async Task<IReadOnlyList<BalanceResult>> GetBalanceResults(
        IReadOnlyList<BalanceRequest> requests,
        CancellationToken ct = default)
    {
        if (requests.Count == 0)
            return [];
        var calls = requests.Select(request => request.Asset.IsNative
            ? new CallRequest(nativeBalanceTarget, SolidityAbi.Concat(GetEthBalanceSelector, SolidityAbi.Word(request.Address)))
            : new CallRequest(request.Asset.ContractAddress!, SolidityAbi.Concat(BalanceOfSelector, SolidityAbi.Word(request.Address)))).ToList();
        var results = await multicall.Aggregate3(calls, BlockTag.Latest, ct);
        var balances = new List<BalanceResult>(results.Count);
        for (var i = 0; i < results.Count; i++)
        {
            if (!results[i].Success || results[i].Data.Length < 32)
                balances.Add(new BalanceResult(false, BigInteger.Zero, $"0x{Convert.ToHexString(results[i].Data)}"));
            else
                balances.Add(new BalanceResult(true, SolidityAbi.ReadUint(results[i].Data, 0)));
        }

        return balances;
    }

    public async Task<Observation> ObserveBalances(
        IReadOnlyList<BalanceRequest> requests,
        CancellationToken ct = default)
    {
        var observations = new ObservedBalance[requests.Count];
        var requestChunkSize = MaxBatch;
        var chunkCount = (requests.Count + requestChunkSize - 1) / requestChunkSize;
        await Parallel.ForEachAsync(
            Enumerable.Range(0, chunkCount),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (chunkIndex, token) =>
        {
            var start = chunkIndex * requestChunkSize;
            var chunk = requests.Skip(start).Take(requestChunkSize).ToArray();
            var aggregate = await multicall.Aggregate3WithBlockNumber(chunk.Select(ToBalanceCall).ToArray(), token);
            if (aggregate.Results.Count != chunk.Length)
                throw new ChainRpcException("RPC returned an incomplete balance batch.");

            for (var index = 0; index < chunk.Length; index++)
            {
                var result = aggregate.Results[index];
                var balance = !result.Success || result.Data.Length < 32
                    ? new BalanceResult(false, BigInteger.Zero, $"0x{Convert.ToHexString(result.Data)}")
                    : new BalanceResult(true, SolidityAbi.ReadUint(result.Data, 0));
                observations[start + index] = new ObservedBalance(
                    chunk[index], balance, aggregate.BlockNumber);
            }
        });

        return new Observation(observations);
    }

    private CallRequest ToBalanceCall(BalanceRequest request) =>
        request.Asset.IsNative
            ? new CallRequest(nativeBalanceTarget, SolidityAbi.Concat(GetEthBalanceSelector, SolidityAbi.Word(request.Address)))
            : new CallRequest(request.Asset.ContractAddress!, SolidityAbi.Concat(BalanceOfSelector, SolidityAbi.Word(request.Address)));

    public async Task<IReadOnlyList<string>> GetCodes(IReadOnlyList<string> addresses, CancellationToken ct = default)
    {
        if (addresses.Count == 0)
            return [];
        var raw = await rpc.GetCodeBatch(addresses, BlockTag.Latest, ct);
        return raw.Select(r => r ?? throw new ChainRpcException("A code read failed.")).ToList();
    }
}
