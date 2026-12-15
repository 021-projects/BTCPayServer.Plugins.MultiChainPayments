// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using Microsoft.Extensions.Logging;
using Nethereum.Hex.HexTypes;
using Nethereum.JsonRpc.Client;
using Nethereum.RPC.Eth;
using Nethereum.RPC.Eth.Blocks;
using Nethereum.RPC.Eth.DTOs;
using Nethereum.RPC.Eth.Transactions;
using Nethereum.Web3;

namespace BTCPayServer.Plugins.MultiChainPayments.Rpc;

public sealed class EvmRpcOptions
{
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan FullBlockBatchTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public int MaxCachedClients { get; set; } = 32;
    public int MaxRetries { get; set; } = 2;
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(500);
    public int BatchChunkSize { get; set; } = 100;
    public int BreakerThreshold { get; set; } = 5;
    public TimeSpan BreakerOpenFor { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Nethereum-backed client for one endpoint, adding retries and a circuit breaker. The URL is never included in
/// diagnostics; only the host is used.
/// </summary>
public sealed class EvmRpcClient : IEvmRpcClient, IDisposable
{
    private const string TransferEventTopic = "0xddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";

    private readonly RpcClient _client;
    private readonly RpcClient _fullBlockClient;
    private readonly Web3 _web3;
    private readonly ResilientExecutor _executor;
    private readonly EvmRpcOptions _options;
    private readonly ILogger _logger;
    private readonly HttpClient _http;
    private readonly HttpClient _fullBlockHttp;
    private readonly IDisposable? _handlerLease;
    private int _disposed;
    private long _nextId;

    public EvmRpcClient(
        HttpClient http,
        HttpClient fullBlockHttp,
        Uri endpoint,
        ILogger logger,
        EvmRpcOptions? options = null,
        IDisposable? handlerLease = null)
        : this(http, fullBlockHttp, endpoint, logger, options, handlerLease, new AdaptiveRpcThrottle())
    {
    }

    internal EvmRpcClient(
        HttpClient http,
        HttpClient fullBlockHttp,
        Uri endpoint,
        ILogger logger,
        EvmRpcOptions? options,
        IDisposable? handlerLease,
        AdaptiveRpcThrottle throttle)
    {
        _http = http;
        _fullBlockHttp = fullBlockHttp;
        _handlerLease = handlerLease;
        _options = options ?? new EvmRpcOptions();
        _logger = logger;
        _executor = new ResilientExecutor(
            endpoint,
            logger,
            _options.MaxRetries,
            _options.RetryBaseDelay,
            new CircuitBreaker(_options.BreakerThreshold, _options.BreakerOpenFor),
            throttle);
        // No Nethereum logger is attached: it would log request URLs.
        _client = new RpcClient(endpoint, http);
        _fullBlockClient = new RpcClient(endpoint, fullBlockHttp);
        _web3 = new Web3(_client);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            _http.Dispose();
        }
        finally
        {
            try
            {
                _fullBlockHttp.Dispose();
            }
            finally
            {
                _handlerLease?.Dispose();
            }
        }
    }

    public async Task<BigInteger> ChainId(CancellationToken ct = default)
    {
        RpcCallCounter.Record("eth_chainId");
        return (await Execute(() => _web3.Eth.ChainId.SendRequestAsync(), ct)).Value;
    }

    public Task<string> GetCode(string address, BlockTag block = default, CancellationToken ct = default)
    {
        RpcCallCounter.Record("eth_getCode");
        return Execute(async () => await _web3.Eth.GetCode.SendRequestAsync(address, block.ToParameter()) ?? "0x", ct);
    }

    public Task<string> Call(string to, byte[] data, BlockTag block = default, CancellationToken ct = default)
    {
        RpcCallCounter.Record("eth_call");
        return Execute(async () => await _web3.Eth.Transactions.Call.SendRequestAsync(
            new CallInput { To = to, Data = SolidityAbi.ToHex(data) }, block.ToParameter()) ?? throw new ChainRpcException("eth_call returned null."), ct);
    }

    public async Task<long> BlockNumber(CancellationToken ct = default)
    {
        RpcCallCounter.Record("eth_blockNumber");
        var n = (await Execute(() => _web3.Eth.Blocks.GetBlockNumber.SendRequestAsync(), ct)).Value;
        return n > long.MaxValue ? throw new ChainRpcException("Block number out of range.") : (long)n;
    }

    public async Task<TransactionInfo?> GetTransactionInfo(string hash, CancellationToken ct = default)
    {
        RpcCallCounter.Record("eth_getTransactionByHash");
        var transaction = await Execute(
            () => _web3.Eth.Transactions.GetTransactionByHash.SendRequestAsync(hash), ct);
        return transaction is null
            ? null
            : new TransactionInfo(
                transaction.TransactionHash,
                transaction.From,
                transaction.BlockNumber is null ? null : ToLong(transaction.BlockNumber, "number"),
                transaction.BlockHash,
                transaction.To,
                transaction.Input);
    }

    public Task<BlockInfo?> GetBlock(BlockTag block, bool fullTransactions = false, CancellationToken ct = default)
    {
        RpcCallCounter.Record("eth_getBlockByNumber");
        return Execute(async () => fullTransactions
            ? ToBlockInfo(await _web3.Eth.Blocks.GetBlockWithTransactionsByNumber.SendRequestAsync(block.ToParameter()))
            : ToBlockInfo(await _web3.Eth.Blocks.GetBlockWithTransactionsHashesByNumber.SendRequestAsync(block.ToParameter())), ct);
    }

    public async Task<IReadOnlyList<BlockInfo>> GetBlocksBatch(IReadOnlyList<long> blockNumbers, CancellationToken ct = default)
    {
        var blocks = new List<BlockInfo>(blockNumbers.Count);
        foreach (var chunk in blockNumbers.Chunk(10))
        {
            RpcCallCounter.Record("eth_getBlockByNumber", chunk.Length);
            var items = await SendBatch<BlockWithTransactionHashes>(
                _client, chunk.Length, (i, id) =>
                {
                    var request = new EthGetBlockWithTransactionsHashesByNumber(_client);
                    return request.BuildRequest(BlockTag.At(chunk[i]).ToParameter(), id);
                }, ct, retryRpcErrors: true);
            blocks.AddRange(items.Select(item => item.HasError || item.Response is null
                ? throw new ChainRpcException("eth_getBlockByNumber batch entry failed.", transient: true)
                : ToBlockInfo(item.Response) ?? throw new ChainRpcException("eth_getBlockByNumber returned null.", transient: true)));
        }
        return blocks;
    }

    public async Task<IReadOnlyList<BlockInfo>> GetBlocksWithTransactionsBatch(IReadOnlyList<long> blockNumbers, CancellationToken ct = default)
    {
        var blocks = new List<BlockInfo>(blockNumbers.Count);
        foreach (var chunk in blockNumbers.Chunk(10))
        {
            RpcCallCounter.Record("eth_getBlockByNumber", chunk.Length);
            var items = await SendBatch<BlockWithTransactions>(
                _fullBlockClient, chunk.Length, (i, id) =>
                {
                    var request = new EthGetBlockWithTransactionsByNumber(_fullBlockClient);
                    return request.BuildRequest(BlockTag.At(chunk[i]).ToParameter(), id);
                }, ct, retryRpcErrors: true);
            var resolved = items.Select(item => item.HasError || item.Response is null
                ? throw new ChainRpcException("eth_getBlockByNumber full transaction batch entry failed.", transient: true)
                : ToBlockInfo(item.Response) ?? throw new ChainRpcException("eth_getBlockByNumber returned null.", transient: true))
                .ToArray();
            var missingBlocks = chunk
                .Where(number => resolved.All(block => block.Number != number))
                .ToArray();
            if (items.Count != chunk.Length || missingBlocks.Length > 0)
                _logger.LogWarning(
                    "eth_getBlockByNumber full transaction batch was incomplete: requested blocks {RequestedBlocks}, requested count {RequestedCount}, response count {ResponseCount}, missing block numbers {MissingBlocks}",
                    string.Join(",", chunk),
                    chunk.Length,
                    items.Count,
                    string.Join(",", missingBlocks));
            blocks.AddRange(resolved);
        }
        return blocks;
    }

    public async Task<IReadOnlyList<TokenTransferLogInfo>> GetTransferLogs(
        long fromBlock,
        long toBlock,
        IReadOnlyList<string> tokenAddresses,
        IReadOnlyList<string> recipients,
        CancellationToken ct = default)
    {
        if (recipients.Count == 0)
            return [];

        var contracts = tokenAddresses
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var recipientTopics = recipients
            .Select(address => "0x" + address[2..].PadLeft(64, '0'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        async Task<IReadOnlyList<TokenTransferLogInfo>> GetLogsInRange(long from, long to)
        {
            try
            {
                RpcCallCounter.Record("eth_getLogs");
                return await Execute(async () =>
                {
                    var filter = new NewFilterInput
                    {
                        FromBlock = BlockTag.At(from).ToParameter(),
                        ToBlock = BlockTag.At(to).ToParameter(),
                        Address = contracts.Length == 0 ? null : contracts,
                        Topics = [TransferEventTopic, null!, recipientTopics]
                    };
                    var logs = await _web3.Eth.Filters.GetLogs.SendRequestAsync(filter);
                    var transfers = new List<TokenTransferLogInfo>();
                    foreach (var log in logs ?? [])
                    {
                        if (log.Topics is not { Length: > 2 } ||
                            !string.Equals(log.Topics[0]?.ToString(), TransferEventTopic, StringComparison.OrdinalIgnoreCase) ||
                            !EvmAddressCodec.Instance.TryParse(log.Address, out var contract, out _))
                            continue;

                        var recipientTopic = log.Topics[2]?.ToString();
                        if (recipientTopic is not { Length: 66 } ||
                            !recipientTopic.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                            !recipientTopic.AsSpan(2).ToString().All(Uri.IsHexDigit) ||
                            log.BlockNumber is null)
                            continue;

                        transfers.Add(new TokenTransferLogInfo(
                            ToLong(log.BlockNumber, "number"),
                            contract,
                            "0x" + recipientTopic[^40..].ToLowerInvariant(),
                            log.TransactionHash ?? throw new ChainRpcException("Transfer log is missing its transaction hash."),
                            ToLong(log.LogIndex, "log index"),
                            SolidityAbi.DecodeUint(log.Data ?? "0x")));
                    }

                    return (IReadOnlyList<TokenTransferLogInfo>)transfers;
                }, ct);
            }
            catch (RpcLogQueryLimitException) when (from < to)
            {
                var midpoint = from + (to - from) / 2;
                var firstHalf = await GetLogsInRange(from, midpoint);
                var secondHalf = await GetLogsInRange(midpoint + 1, to);
                return firstHalf.Concat(secondHalf).ToList();
            }
        }

        return await GetLogsInRange(fromBlock, toBlock);
    }

    public async Task<IReadOnlyList<CallResult>> CallBatch(IReadOnlyList<CallRequest> calls, BlockTag block = default, CancellationToken ct = default)
    {
        var all = new List<CallResult>(calls.Count);
        foreach (var chunk in calls.Chunk(Math.Max(1, _options.BatchChunkSize)))
        {
            RpcCallCounter.Record("eth_call", chunk.Length);
            var items = await SendBatch<string>(
                _client, chunk.Length, (i, id) =>
                {
                    var call = new EthCall(_client);
                    return call.BuildRequest(
                        new CallInput { To = chunk[i].Target, Data = SolidityAbi.ToHex(chunk[i].Data) },
                        block.ToParameter(), id);
                }, ct);
            all.AddRange(items.Select(item => item.HasError
                ? new CallResult(false, [])
                : new CallResult(true, SolidityAbi.FromHex(item.Response ?? throw new ChainRpcException("RPC response is missing entries.", transient: true)))));
        }
        return all;
    }

    public async Task<IReadOnlyList<string?>> GetCodeBatch(IReadOnlyList<string> addresses, BlockTag block = default, CancellationToken ct = default)
    {
        var all = new List<string?>(addresses.Count);
        foreach (var chunk in addresses.Chunk(Math.Max(1, _options.BatchChunkSize)))
        {
            RpcCallCounter.Record("eth_getCode", chunk.Length);
            var items = await SendBatch<string>(
                _client, chunk.Length, (i, id) =>
            {
                var code = new EthGetCode(_client);
                return code.BuildRequest(chunk[i], block.ToParameter(), id);
            }, ct);
            all.AddRange(items.Select(item => item.HasError ? null : item.Response));
        }
        return all;
    }

    public async Task<IReadOnlyList<BigInteger?>> GetBalanceBatch(
        string address,
        IReadOnlyList<long> blockNumbers,
        CancellationToken ct = default)
    {
        var all = new List<BigInteger?>(blockNumbers.Count);
        foreach (var chunk in blockNumbers.Chunk(Math.Max(1, _options.BatchChunkSize)))
        {
            RpcCallCounter.Record("eth_getBalance", chunk.Length);
            var items = await SendBatch<HexBigInteger>(
                _client, chunk.Length, (i, id) =>
            {
                var balance = new EthGetBalance(_client);
                return balance.BuildRequest(address, BlockTag.At(chunk[i]).ToParameter(), id);
            }, ct);
            all.AddRange(items.Select(item =>
                item.HasError || item.Response is null ? (BigInteger?)null : item.Response.Value));
        }
        return all;
    }

    private sealed record RpcRequestResult<TResponse>(bool HasError, TResponse? Response);

    private async Task<List<RpcRequestResult<TResponse>>> SendBatch<TResponse>(
        RpcClient client,
        int count,
        Func<int, long, RpcRequest> createItem,
        CancellationToken ct,
        bool retryRpcErrors = false)
    {
        var baseId = Interlocked.Add(ref _nextId, count) - count;
        var requests = new List<RpcRequest>(count);
        for (var i = 0; i < count; i++)
            requests.Add(createItem(i, baseId + i));

        var responses = await Task.WhenAll(requests.Select(request =>
            Execute(async () =>
            {
                try
                {
                    return new RpcRequestResult<TResponse>(
                        false, await client.SendRequestAsync<TResponse>(request));
                }
                catch (RpcResponseException e) when (retryRpcErrors)
                {
                    throw new ChainRpcException("RPC batch item failed.", transient: true, inner: e);
                }
                catch (RpcResponseException)
                {
                    return new RpcRequestResult<TResponse>(true, default);
                }
            }, ct)));
        return responses.ToList();
    }

    private Task<T> Execute<T>(Func<Task<T>> operation, CancellationToken ct) =>
        _executor.Execute(operation, ct);

    private static BlockInfo? ToBlockInfo(BlockWithTransactionHashes? b)
    {
        if (b is null)
            return null;
        return new BlockInfo(ToLong(b.Number, "number"), b.BlockHash, b.ParentHash, ToLong(b.Timestamp, "timestamp"),
            b.TransactionHashes.Select(h => new TxInfo(h, null)).ToList());
    }

    private static BlockInfo? ToBlockInfo(BlockWithTransactions? b)
    {
        if (b is null)
            return null;
        return new BlockInfo(ToLong(b.Number, "number"), b.BlockHash, b.ParentHash, ToLong(b.Timestamp, "timestamp"),
            b.Transactions.Select(t => new TxInfo(
                t.TransactionHash, t.To?.ToLowerInvariant(), t.Value?.Value ?? BigInteger.Zero)).ToList());
    }

    private static long ToLong(HexBigInteger? v, string name) =>
        v is not null && v.Value <= long.MaxValue ? (long)v.Value : throw new ChainRpcException($"Invalid block {name}.");
}

/// <summary>Creates and caches one client per URL, sharing an SSRF-guarded connection handler.</summary>
public sealed class EvmRpcClientFactory : IEvmRpcClientFactory, IDisposable
{
    private static readonly TimeSpan ClientIdleTimeout = TimeSpan.FromMinutes(10);
    private readonly IdleCache<string, EvmRpcClient> _clients;
    private readonly GuardedHttpClientFactory _httpFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly EvmRpcOptions _options;

    public EvmRpcClientFactory(
        RpcUrlPolicy policy,
        ILoggerFactory loggerFactory,
        EvmRpcOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _loggerFactory = loggerFactory;
        _options = options ?? new EvmRpcOptions();
        var clock = timeProvider ?? TimeProvider.System;
        _httpFactory = new GuardedHttpClientFactory(policy, _options.Timeout);
        _clients = new IdleCache<string, EvmRpcClient>(
            clock,
            ClientIdleTimeout,
            maxEntries: _options.MaxCachedClients,
            capacityError: () => new ChainRpcUnavailableException(
                "The server RPC client limit is reached; retry after an idle client expires."));
    }

    public IEvmRpcClientLease Acquire(
        Uri endpoint,
        IReadOnlyList<KeyValuePair<string, string>>? headers = null)
    {
        var clientKey = $"{endpoint.AbsoluteUri}\n{RpcHeaderParser.Fingerprint(headers)}";
        var lease = _clients.GetOrCreate(clientKey, _ =>
        {
            var handlerLease = _httpFactory.AcquireClientLease();
            var throttle = new AdaptiveRpcThrottle();
            HttpClient? http = null;
            HttpClient? fullBlockHttp = null;
            try
            {
                http = _httpFactory.Create(_options.Timeout);
                fullBlockHttp = _httpFactory.Create(_options.FullBlockBatchTimeout);
                AddHeaders(http, headers);
                AddHeaders(fullBlockHttp, headers);
                var client = new EvmRpcClient(
                    http,
                    fullBlockHttp,
                    endpoint,
                    _loggerFactory.CreateLogger<EvmRpcClient>(),
                    _options,
                    handlerLease,
                    throttle);
                http = null;
                fullBlockHttp = null;
                return client;
            }
            catch
            {
                http?.Dispose();
                fullBlockHttp?.Dispose();
                handlerLease.Dispose();
                throw;
            }
        });
        return new RpcClientLease(lease);
    }

    private static void AddHeaders(
        HttpClient client,
        IReadOnlyList<KeyValuePair<string, string>>? headers)
    {
        if (headers is null)
            return;

        foreach (var (name, value) in headers)
            if (!client.DefaultRequestHeaders.TryAddWithoutValidation(name, value))
                throw new InvalidOperationException($"RPC header '{name}' cannot be added to requests.");
    }

    private sealed class RpcClientLease(IdleCache<string, EvmRpcClient>.Entry.Lease lease) : IEvmRpcClientLease
    {
        private IdleCache<string, EvmRpcClient>.Entry.Lease? _lease = lease;

        public IEvmRpcClient Value =>
            (_lease ?? throw new ObjectDisposedException(nameof(RpcClientLease))).Value;

        public IEvmRpcClientLease Clone() =>
            new RpcClientLease((_lease ?? throw new ObjectDisposedException(nameof(RpcClientLease))).Clone());

        public void Dispose() => Interlocked.Exchange(ref _lease, null)?.Dispose();
    }

    public void Dispose()
    {
        _clients.Dispose();
        _httpFactory.Dispose();
    }
}
