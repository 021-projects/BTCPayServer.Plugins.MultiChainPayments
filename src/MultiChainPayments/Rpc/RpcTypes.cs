// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using Nethereum.RPC.Eth.DTOs;

namespace BTCPayServer.Plugins.MultiChainPayments.Rpc;

/// <summary>A block selector: the "latest" tag or an explicit height.</summary>
public readonly record struct BlockTag
{
    private BlockTag(long? number) => Number = number;
    public long? Number { get; }
    public static BlockTag Latest => default;
    public static BlockTag At(long number) => new(number);
    public BlockParameter ToParameter() => Number is { } n ? new BlockParameter((ulong)n) : BlockParameter.CreateLatest();
}

public sealed record TxInfo(string Hash, string? To, BigInteger Value = default);

public sealed record TransactionInfo(
    string Hash,
    string? From,
    long? BlockNumber,
    string? BlockHash,
    string? To = null,
    string? Input = null);

public sealed record TokenTransferLogInfo(
    long BlockNumber,
    string Contract,
    string Recipient,
    string TransactionHash,
    long LogIndex = 0,
    BigInteger Value = default);

public sealed record BlockInfo(long Number, string Hash, string ParentHash, long Timestamp, IReadOnlyList<TxInfo> Transactions);

public interface IEvmRpcClient
{
    Task<BigInteger> ChainId(CancellationToken ct = default);
    Task<string> GetCode(string address, BlockTag block = default, CancellationToken ct = default);
    Task<string> Call(string to, byte[] data, BlockTag block = default, CancellationToken ct = default);
    Task<long> BlockNumber(CancellationToken ct = default);
    Task<TransactionInfo?> GetTransactionInfo(string hash, CancellationToken ct = default);
    Task<BlockInfo?> GetBlock(BlockTag block, bool fullTransactions = false, CancellationToken ct = default);
    Task<IReadOnlyList<BlockInfo>> GetBlocksBatch(IReadOnlyList<long> blockNumbers, CancellationToken ct = default);
    Task<IReadOnlyList<BlockInfo>> GetBlocksWithTransactionsBatch(IReadOnlyList<long> blockNumbers, CancellationToken ct = default);
    Task<IReadOnlyList<TokenTransferLogInfo>> GetTransferLogs(
        long fromBlock,
        long toBlock,
        IReadOnlyList<string> tokenAddresses,
        IReadOnlyList<string> recipients,
        CancellationToken ct = default);

    /// <summary>One JSON-RPC batch of eth_call. A failed entry is reported as an unsuccessful result.</summary>
    Task<IReadOnlyList<CallResult>> CallBatch(IReadOnlyList<CallRequest> calls, BlockTag block = default, CancellationToken ct = default);

    /// <summary>One JSON-RPC batch of eth_getCode. A failed entry is null.</summary>
    Task<IReadOnlyList<string?>> GetCodeBatch(IReadOnlyList<string> addresses, BlockTag block = default, CancellationToken ct = default);

    /// <summary>Historical balance states. A failed or unavailable entry is null.</summary>
    Task<IReadOnlyList<BigInteger?>> GetBalanceBatch(string address, IReadOnlyList<long> blockNumbers, CancellationToken ct = default);
}

public interface IEvmRpcClientFactory
{
    /// <summary>Returns a client for an endpoint and its headers so circuit-breaker state is shared.</summary>
    IEvmRpcClientLease Acquire(
        Uri endpoint,
        IReadOnlyList<KeyValuePair<string, string>>? headers = null);
}

public interface IEvmRpcClientLease : IDisposable
{
    IEvmRpcClient Value { get; }
    IEvmRpcClientLease Clone();
}
