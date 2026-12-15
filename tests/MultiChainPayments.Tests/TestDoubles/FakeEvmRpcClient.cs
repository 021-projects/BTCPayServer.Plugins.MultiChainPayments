using System.Numerics;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;

namespace MultiChainPayments.Tests.TestDoubles;

public sealed class FakeEvmRpcClient : IEvmRpcClient
{
    public Func<CancellationToken, Task<BigInteger>> ChainIdCall { get; set; } =
        _ => Task.FromResult(BigInteger.One);
    public Func<string, BlockTag, CancellationToken, Task<string>> GetCodeCall { get; set; } =
        (_, _, _) => Task.FromResult("0x");
    public Func<string, byte[], BlockTag, CancellationToken, Task<string>> CallCall { get; set; } =
        (_, _, _, _) => Task.FromResult("0x");
    public Func<CancellationToken, Task<long>> BlockNumberCall { get; set; } =
        _ => Task.FromResult(0L);
    public Func<string, CancellationToken, Task<TransactionInfo?>> GetTransactionInfoCall { get; set; } =
        (_, _) => Task.FromResult<TransactionInfo?>(null);
    public Func<BlockTag, bool, CancellationToken, Task<BlockInfo?>> GetBlockCall { get; set; } =
        (_, _, _) => Task.FromResult<BlockInfo?>(null);
    public Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyList<BlockInfo>>> GetBlocksBatchCall { get; set; } =
        (_, _) => Task.FromResult<IReadOnlyList<BlockInfo>>([]);
    public Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyList<BlockInfo>>> GetBlocksWithTransactionsBatchCall { get; set; } =
        (_, _) => Task.FromResult<IReadOnlyList<BlockInfo>>([]);
    public Func<long, long, IReadOnlyList<string>, IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<TokenTransferLogInfo>>> GetTransferLogsCall { get; set; } =
        (_, _, _, _, _) => Task.FromResult<IReadOnlyList<TokenTransferLogInfo>>([]);
    public Func<IReadOnlyList<CallRequest>, BlockTag, CancellationToken, Task<IReadOnlyList<CallResult>>> CallBatchCall { get; set; } =
        (_, _, _) => Task.FromResult<IReadOnlyList<CallResult>>([]);
    public Func<IReadOnlyList<string>, BlockTag, CancellationToken, Task<IReadOnlyList<string?>>> GetCodeBatchCall { get; set; } =
        (_, _, _) => Task.FromResult<IReadOnlyList<string?>>([]);
    public Func<string, IReadOnlyList<long>, CancellationToken, Task<IReadOnlyList<BigInteger?>>> GetBalanceBatchCall { get; set; } =
        (_, _, _) => Task.FromResult<IReadOnlyList<BigInteger?>>([]);
    public Task<BigInteger> ChainId(CancellationToken ct = default) => ChainIdCall(ct);
    public Task<string> GetCode(string address, BlockTag block = default, CancellationToken ct = default) => GetCodeCall(address, block, ct);
    public Task<string> Call(string to, byte[] data, BlockTag block = default, CancellationToken ct = default) => CallCall(to, data, block, ct);
    public Task<long> BlockNumber(CancellationToken ct = default) => BlockNumberCall(ct);
    public Task<TransactionInfo?> GetTransactionInfo(string hash, CancellationToken ct = default) =>
        GetTransactionInfoCall(hash, ct);
    public Task<BlockInfo?> GetBlock(BlockTag block, bool fullTransactions = false, CancellationToken ct = default) =>
        GetBlockCall(block, fullTransactions, ct);
    public Task<IReadOnlyList<BlockInfo>> GetBlocksBatch(IReadOnlyList<long> blockNumbers, CancellationToken ct = default) =>
        GetBlocksBatchCall(blockNumbers, ct);
    public Task<IReadOnlyList<BlockInfo>> GetBlocksWithTransactionsBatch(IReadOnlyList<long> blockNumbers, CancellationToken ct = default) =>
        GetBlocksWithTransactionsBatchCall(blockNumbers, ct);
    public Task<IReadOnlyList<TokenTransferLogInfo>> GetTransferLogs(
        long fromBlock, long toBlock, IReadOnlyList<string> tokenAddresses, IReadOnlyList<string> recipients,
        CancellationToken ct = default) =>
        GetTransferLogsCall(fromBlock, toBlock, tokenAddresses, recipients, ct);
    public Task<IReadOnlyList<CallResult>> CallBatch(
        IReadOnlyList<CallRequest> calls, BlockTag block = default, CancellationToken ct = default) =>
        CallBatchCall(calls, block, ct);
    public Task<IReadOnlyList<string?>> GetCodeBatch(
        IReadOnlyList<string> addresses, BlockTag block = default, CancellationToken ct = default) =>
        GetCodeBatchCall(addresses, block, ct);
    public Task<IReadOnlyList<BigInteger?>> GetBalanceBatch(
        string address, IReadOnlyList<long> blockNumbers, CancellationToken ct = default) =>
        GetBalanceBatchCall(address, blockNumbers, ct);
}
