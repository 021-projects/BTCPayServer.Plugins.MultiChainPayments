// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;

public sealed class EvmFamily(
    IEvmEndpointFactory endpoints,
    FungibleTokenCatalog tokenCatalog,
    ChainOptionsRegistry chainOptions) : IChainFamily
{
    public ChainFamily Family => ChainFamily.Evm;

    public IAddressCodec Addresses => EvmAddressCodec.Instance;
    public IVaultAddressDeriver Vaults { get; } = new Create2Deriver(0xff, EvmAddressCodec.Instance);
    public IPaymentLinkBuilder Links { get; } = Eip681LinkBuilder.Instance;
    public ITxHashFormat TxHashes { get; } = EvmTxHashFormat.Instance;

    public IChainClient CreateClient(
        ChainDescriptor chain,
        Uri rpcUrl,
        IReadOnlyList<KeyValuePair<string, string>>? rpcHeaders = null)
    {
        if (chain.Family != Family)
            throw new ArgumentException($"Chain '{chain.Key}' is not an EVM chain.", nameof(chain));
        if (chain.NetworkId == 0)
            throw new ArgumentException($"Chain '{chain.Key}' has an invalid network ID.", nameof(chain));
        var trackedTokens = tokenCatalog.GetTokens()
            .Where(token => string.Equals(token.ChainKey, chain.Key.Value, StringComparison.Ordinal))
            .Select(token => token.GetAsset(Addresses))
            .ToArray();
        var options = chainOptions.Get(chain);
        return new EvmChainClient(
            chain, endpoints.Create(rpcUrl, options.MulticallChunkSize, rpcHeaders), Addresses, chain.NetworkId,
            NativeDepositDiscovery.BalanceHistory, trackedTokens, options.MaxLogRecipients);
    }

    public sealed class EvmTxHashFormat : ITxHashFormat
    {
        public static EvmTxHashFormat Instance { get; } = new();
        private EvmTxHashFormat() { }
        public bool IsValid(string transactionHash) =>
            transactionHash.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            transactionHash.Length == 66 &&
            transactionHash.Skip(2).All(Uri.IsHexDigit);
    }

    public sealed class Eip681LinkBuilder : IPaymentLinkBuilder
    {
        public static Eip681LinkBuilder Instance { get; } = new();
        private Eip681LinkBuilder() { }

        public string? Build(
            ChainDescriptor chain,
            AssetDescriptor asset,
            string? destination,
            ulong? networkId,
            BigInteger due)
        {
            if (string.IsNullOrEmpty(destination))
                return null;

            var target = (asset.Id.IsNative ? destination : asset.Id.ContractAddress!).ToLowerInvariant();
            if (networkId is { } id)
                target += "@" + id.ToString(CultureInfo.InvariantCulture);
            if (!asset.Id.IsNative)
            {
                return $"ethereum:{target}/transfer?address={destination.ToLowerInvariant()}&uint256={due.ToString(CultureInfo.InvariantCulture)}";
            }

            return due <= BigInteger.Zero
                ? "ethereum:" + target
                : $"ethereum:{target}?value={due.ToString(CultureInfo.InvariantCulture)}";
        }

    }
}

public sealed class EvmChainClient(
    ChainDescriptor chain,
    EvmEndpoint endpoint,
    IAddressCodec addresses,
    ulong expectedNetworkId,
    NativeDepositDiscovery nativeDiscovery,
    IReadOnlyList<AssetId>? trackedTokens = null,
    int maxLogRecipients = 100) : IChainClient
{
    private const int SearchFanout = 8;
    private const int StateWindowBlocks = 120;
    private const int MaxFallbackScanBlocks = 200;
    private const int MaxSearchProbes = 600;
    private const int ReverseLookupBatchSize = 10;

    private readonly record struct BalanceSegment(long Lo, BigInteger BalanceLo, long Hi, BigInteger BalanceHi);
    private readonly record struct BalanceChange(long BlockNumber, BigInteger Delta);
    private sealed record LocatedTransfer(long BlockNumber, ResolvedTransfer Transfer);

    private readonly IReadOnlyList<AssetId> _trackedTokens = trackedTokens ?? Array.Empty<AssetId>();
    private readonly int _maxLogRecipients = Math.Max(1, maxLogRecipients);
    public ChainCapabilities Capabilities => new(
        new Probabilistic(chain.Timing.DefaultConfirmations),
        nativeDiscovery);

    public async Task VerifyNetwork(CancellationToken ct = default)
    {
        var actualNetworkId = await endpoint.Rpc.ChainId(ct);
        if (actualNetworkId != expectedNetworkId)
            throw new ChainRpcException($"RPC network identity mismatch for {chain.DisplayName}.");
    }

    public async Task<HeadInfo> GetHead(CancellationToken ct = default)
    {
        var block = await endpoint.Rpc.GetBlock(BlockTag.Latest, false, ct);
        return block is null
            ? throw new ChainRpcException("Head block is not available.", null, true)
            : new HeadInfo(block.Number, block.Hash);
    }

    public async Task<IReadOnlyDictionary<long, string>> GetBlockHashes(
        IReadOnlyList<long> numbers,
        CancellationToken ct = default)
    {
        if (numbers.Count == 0)
            return new Dictionary<long, string>();
        var blocks = await endpoint.Rpc.GetBlocksBatch(numbers, ct);
        if (blocks.Count != numbers.Count)
            throw new ChainRpcException("RPC returned an incomplete block-hash batch.");
        return blocks.ToDictionary(block => block.Number, block => block.Hash);
    }

    public Task<Observation> ObserveBalances(
        IReadOnlyList<BalanceRequest> requests,
        CancellationToken ct = default) => endpoint.Reader.ObserveBalances(requests, ct);

    public async Task<IReadOnlyList<AccountKind>> GetAccountKinds(
        IReadOnlyList<string> addressesToCheck,
        CancellationToken ct = default)
    {
        var codes = await endpoint.Reader.GetCodes(addressesToCheck, ct);
        return codes.Select(addresses.ClassifyCode).ToList();
    }

    public async Task<IReadOnlyList<bool>> GetVaultUsage(
        IReadOnlyList<string> addressesToCheck,
        CancellationToken ct = default,
        IReadOnlySet<AssetId>? excludedAssets = null)
    {
        var assets = new[] { AssetId.Native }.Concat(_trackedTokens)
            .Where(asset => excludedAssets?.Contains(asset) != true)
            .ToList();
        if (assets.Count == 0)
            return addressesToCheck.Select(_ => false).ToList();
        var requests = addressesToCheck
            .SelectMany(address => assets.Select(asset => new BalanceRequest(address, asset)))
            .ToList();
        var balances = await endpoint.Reader.GetBalanceResults(requests, ct);
        if (balances.Count != requests.Count)
            throw new ChainRpcException("RPC returned an incomplete vault-balance batch.");

        for (var assetIndex = 0; assetIndex < assets.Count; assetIndex++)
        {
            var failures = addressesToCheck
                .Select((address, addressIndex) => (address, result: balances[addressIndex * assets.Count + assetIndex]))
                .Where(item => !item.result.Success)
                .Select(item => new BalanceReadFailure(item.address, item.result.ErrorData))
                .ToList();
            if (failures.Count > 0)
                throw new AssetBalanceReadException(assets[assetIndex], failures);
        }

        var usage = new List<bool>(addressesToCheck.Count);
        for (var addressIndex = 0; addressIndex < addressesToCheck.Count; addressIndex++)
        {
            var firstBalance = addressIndex * assets.Count;
            var hasBalance = false;
            for (var assetIndex = 0; assetIndex < assets.Count; assetIndex++)
                hasBalance |= !balances[firstBalance + assetIndex].Value.IsZero;
            usage.Add(hasBalance);
        }

        return usage;
    }

    public async Task<IReadOnlyList<IncomingTransfer>> ScanIncoming(
        long from,
        long to,
        WatchedSet watched,
        CancellationToken ct = default)
    {
        if (to < from || watched.Assets.Count == 0)
            return [];

        var watchedAddresses = watched.Assets
            .GroupBy(asset => (Address: asset.Address.ToLowerInvariant(), Asset: asset.Asset.Key.ToLowerInvariant()))
            .ToDictionary(group => group.Key, group => group.First().Address);
        var nativeRecipients = watched.Assets.Where(asset => asset.Asset.IsNative)
            .GroupBy(asset => asset.Address.ToLowerInvariant(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Address, StringComparer.Ordinal);
        var incoming = new HashSet<IncomingTransfer>();
        if (nativeDiscovery == NativeDepositDiscovery.BlockScan && nativeRecipients.Count > 0)
        {
            var blockNumbers = new List<long>();
            for (var number = from; ; number++)
            {
                blockNumbers.Add(number);
                if (number == to)
                    break;
            }

            var blocks = await endpoint.Rpc.GetBlocksWithTransactionsBatch(blockNumbers, ct);
            foreach (var block in blocks)
            foreach (var transaction in block.Transactions)
                if (transaction.To is { } recipient &&
                    nativeRecipients.TryGetValue(recipient.ToLowerInvariant(), out var watchedAddress) &&
                    transaction.Value > BigInteger.Zero)
                    incoming.Add(new IncomingTransfer(
                        block.Number, watchedAddress, AssetId.Native, transaction.Hash, Value: transaction.Value));
        }

        var recipients = watched.Assets.Where(asset => !asset.Asset.IsNative).Select(asset => asset.Address)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var recipientChunk in recipients.Chunk(_maxLogRecipients))
        {
            var logs = await GetTransferLogsInRange(from, to, recipientChunk);
            foreach (var log in logs)
            {
                var asset = AssetId.FungibleToken(log.Contract, addresses);
                if (watchedAddresses.TryGetValue(
                        (log.Recipient.ToLowerInvariant(), asset.Key.ToLowerInvariant()),
                        out var watchedAddress))
                    incoming.Add(new IncomingTransfer(
                        log.BlockNumber, watchedAddress, asset, log.TransactionHash, log.LogIndex, log.Value));
            }
        }

        return incoming.ToList();

        async Task<IReadOnlyList<TokenTransferLogInfo>> GetTransferLogsInRange(
            long rangeStart,
            long rangeEnd,
            IReadOnlyList<string> chunk)
        {
            try
            {
                return await endpoint.Rpc.GetTransferLogs(rangeStart, rangeEnd, [], chunk, ct);
            }
            catch (RpcLogRecipientLimitException) when (chunk.Count > 1)
            {
                var midpoint = chunk.Count / 2;
                var firstHalf = await GetTransferLogsInRange(rangeStart, rangeEnd, chunk.Take(midpoint).ToArray());
                var secondHalf = await GetTransferLogsInRange(rangeStart, rangeEnd, chunk.Skip(midpoint).ToArray());
                return firstHalf.Concat(secondHalf).ToList();
            }
            catch (RpcLogQueryLimitException) when (rangeStart < rangeEnd)
            {
                var midpoint = rangeStart + (rangeEnd - rangeStart) / 2;
                var firstHalf = await GetTransferLogsInRange(rangeStart, midpoint, chunk);
                var secondHalf = await GetTransferLogsInRange(midpoint + 1, rangeEnd, chunk);
                return firstHalf.Concat(secondHalf).ToList();
            }
        }
    }

    public async Task<IReadOnlyList<ResolvedTransfer>> LocateIncomingTransfers(
        string address,
        AssetId asset,
        long afterBlock,
        long throughBlock,
        BigInteger? balanceAtAfterBlock = null,
        CancellationToken ct = default)
    {
        if (!asset.IsNative)
            return await ResolveIncomingTransfers(address, asset, afterBlock, throughBlock, ct);

        var after = Math.Max(0, afterBlock);
        if (after >= throughBlock)
            return [];

        var windowBalances = await GetBalancesWithRetry(address, [after, throughBlock], ct);
        var balanceAtThrough = windowBalances[1] ??
                               throw new ChainRpcException("Historical balance at the observation block is unavailable.", transient: true);
        var recordedBalance = balanceAtAfterBlock ?? windowBalances[0];
        var windowSize = throughBlock - after;

        if (windowBalances[0] is { } balanceAtStart)
        {
            var changes = await SearchBalanceChanges(
                address, after, balanceAtStart, throughBlock, balanceAtThrough, ct);
            if (changes is not null)
                return await AttributeInflows(address, changes, ct);
        }

        if (windowSize <= StateWindowBlocks)
        {
            if (recordedBalance is not { } baseline)
                return [];
            var candidates = await ScanNativeInflows(address, after + 1, throughBlock, ct);
            return await AttributeFallbackCandidates(address, candidates, after, baseline, ct);
        }

        var searchFloor = throughBlock - StateWindowBlocks;
        var floorBalances = await GetBalancesWithRetry(address, [searchFloor], ct);
        if (floorBalances[0] is not { } balanceAtFloor)
            return [];

        var recentChanges = await SearchBalanceChanges(
            address, searchFloor, balanceAtFloor, throughBlock, balanceAtThrough, ct);
        IReadOnlyList<ResolvedTransfer> recent;
        if (recentChanges is not null)
        {
            recent = await AttributeInflows(address, recentChanges, ct);
        }
        else
        {
            var recentCandidates = await ScanNativeInflows(address, searchFloor + 1, throughBlock, ct);
            recent = await AttributeFallbackCandidates(
                address, recentCandidates, searchFloor, balanceAtFloor, ct);
        }

        if (recordedBalance is not { } recorded || recorded == balanceAtFloor)
            return recent;

        var olderSize = searchFloor - after;
        if (olderSize <= 0 || olderSize > MaxFallbackScanBlocks)
            return recent;

        var olderCandidates = await ScanNativeInflows(address, after + 1, searchFloor, ct);
        var older = await AttributeFallbackCandidates(address, olderCandidates, after, recorded, ct);
        return recent.Concat(older).ToList();
    }

    private async Task<IReadOnlyList<BalanceChange>?> SearchBalanceChanges(
        string address,
        long lo,
        BigInteger balanceLo,
        long hi,
        BigInteger balanceHi,
        CancellationToken ct)
    {
        var changes = new List<BalanceChange>();
        var pending = new List<BalanceSegment> { new(lo, balanceLo, hi, balanceHi) };
        var probesUsed = 0;
        while (pending.Count > 0)
        {
            var expansions = new List<(BalanceSegment Segment, long[] Points)>();
            var probeSet = new SortedSet<long>();
            foreach (var segment in pending)
            {
                if (segment.BalanceLo == segment.BalanceHi)
                    continue; // Equal endpoint balances cannot reveal a deposit followed by an equal sweep.
                var width = segment.Hi - segment.Lo;
                if (width == 1)
                {
                    changes.Add(new BalanceChange(segment.Hi, segment.BalanceHi - segment.BalanceLo));
                    continue;
                }

                var parts = (int)Math.Min(SearchFanout, width);
                var points = Enumerable.Range(1, parts - 1)
                    .Select(k => segment.Lo + (long)((BigInteger)width * k / parts))
                    .Distinct()
                    .ToArray();
                expansions.Add((segment, points));
                foreach (var point in points)
                    probeSet.Add(point);
            }

            if (probeSet.Count == 0)
                break;
            probesUsed += probeSet.Count;
            if (probesUsed > MaxSearchProbes)
                return null;

            var probeBlocks = probeSet.ToArray();
            var balances = await GetBalancesWithRetry(address, probeBlocks, ct);
            if (balances.Any(balance => balance is null))
                return null;
            var byBlock = probeBlocks
                .Select((block, index) => (block, balance: balances[index]!.Value))
                .ToDictionary(item => item.block, item => item.balance);

            pending = [];
            foreach (var (segment, points) in expansions)
            {
                var boundaries = new List<(long Block, BigInteger Balance)> { (segment.Lo, segment.BalanceLo) };
                boundaries.AddRange(points.Select(point => (point, byBlock[point])));
                boundaries.Add((segment.Hi, segment.BalanceHi));
                for (var index = 1; index < boundaries.Count; index++)
                {
                    var left = boundaries[index - 1];
                    var right = boundaries[index];
                    if (left.Balance != right.Balance)
                        pending.Add(new BalanceSegment(left.Block, left.Balance, right.Block, right.Balance));
                }
            }
        }

        return changes.OrderBy(change => change.BlockNumber).ToList();
    }

    private async Task<IReadOnlyList<ResolvedTransfer>> AttributeInflows(
        string address,
        IReadOnlyList<BalanceChange> changes,
        CancellationToken ct)
    {
        var positiveChanges = changes.Where(change => change.Delta > BigInteger.Zero).ToArray();
        if (positiveChanges.Length == 0)
            return [];

        var blockNumbers = positiveChanges.Select(change => change.BlockNumber).ToArray();
        var blocks = await endpoint.Rpc.GetBlocksWithTransactionsBatch(blockNumbers, ct);
        var blocksByNumber = blocks.ToDictionary(block => block.Number);
        if (blockNumbers.Any(number => !blocksByNumber.ContainsKey(number)))
            throw new ChainRpcException("RPC omitted a block required for native deposit attribution.", transient: true);

        var transfers = new List<ResolvedTransfer>();
        foreach (var change in positiveChanges)
        {
            var matches = GetNativeMatches(address, blocksByNumber[change.BlockNumber]);
            var total = matches.Aggregate(BigInteger.Zero, (sum, transfer) => sum + transfer.Value);
            if (total > BigInteger.Zero && total <= change.Delta)
                transfers.AddRange(matches);
        }
        return transfers;
    }

    private async Task<IReadOnlyList<LocatedTransfer>> ScanNativeInflows(
        string address,
        long from,
        long to,
        CancellationToken ct)
    {
        if (to < from)
            return [];
        var blockNumbers = Enumerable.Range(0, checked((int)(to - from + 1)))
            .Select(offset => from + offset)
            .ToArray();
        var blocks = await endpoint.Rpc.GetBlocksWithTransactionsBatch(blockNumbers, ct);
        var blocksByNumber = blocks.ToDictionary(block => block.Number);
        if (blockNumbers.Any(number => !blocksByNumber.ContainsKey(number)))
            throw new ChainRpcException("RPC omitted a block required for native deposit fallback.", transient: true);
        return blockNumbers.SelectMany(number => GetNativeMatches(address, blocksByNumber[number])
            .Select(transfer => new LocatedTransfer(number, transfer))).ToList();
    }

    // Full blocks expose top-level transactions only; contract-initiated internal transfers stay unattributed.
    private static IReadOnlyList<ResolvedTransfer> GetNativeMatches(string address, BlockInfo block) =>
        block.Transactions
            .Where(transaction => string.Equals(transaction.To, address, StringComparison.OrdinalIgnoreCase) &&
                                 transaction.Value > BigInteger.Zero)
            .Select(transaction => new ResolvedTransfer(transaction.Hash, transaction.Value))
            .ToList();

    private async Task<IReadOnlyList<ResolvedTransfer>> AttributeFallbackCandidates(
        string address,
        IReadOnlyList<LocatedTransfer> candidates,
        long afterBlock,
        BigInteger balanceAtAfterBlock,
        CancellationToken ct)
    {
        if (candidates.Count == 0)
            return [];
        var candidateBlocks = candidates.Select(candidate => candidate.BlockNumber).Distinct().ToArray();
        var requiredStates = candidateBlocks
            .SelectMany(block => new[] { block - 1, block })
            .Where(block => block > afterBlock)
            .Distinct()
            .Order()
            .ToArray();
        var balances = await GetBalancesWithRetry(address, requiredStates, ct);
        var balancesByBlock = requiredStates
            .Select((block, index) => (block, balance: balances[index]))
            .ToDictionary(item => item.block, item => item.balance);

        var transfers = new List<ResolvedTransfer>();
        foreach (var group in candidates.GroupBy(candidate => candidate.BlockNumber))
        {
            var before = group.Key - 1 == afterBlock
                ? balanceAtAfterBlock
                : balancesByBlock.GetValueOrDefault(group.Key - 1);
            var after = balancesByBlock.GetValueOrDefault(group.Key);
            if (before is not { } previousBalance || after is not { } currentBalance)
                continue;
            var delta = currentBalance - previousBalance;
            var matches = group.Select(candidate => candidate.Transfer).ToArray();
            var total = matches.Aggregate(BigInteger.Zero, (sum, transfer) => sum + transfer.Value);
            if (delta > BigInteger.Zero && total > BigInteger.Zero && total <= delta)
                transfers.AddRange(matches);
        }
        return transfers;
    }

    private async Task<IReadOnlyList<BigInteger?>> GetBalancesWithRetry(
        string address,
        IReadOnlyList<long> blockNumbers,
        CancellationToken ct)
    {
        var balances = await endpoint.Rpc.GetBalanceBatch(address, blockNumbers, ct);
        if (balances.Count != blockNumbers.Count)
            throw new ChainRpcException("RPC returned an incomplete historical-balance batch.", transient: true);
        var missingIndexes = balances.Select((balance, index) => (balance, index))
            .Where(item => item.balance is null)
            .Select(item => item.index)
            .ToArray();
        if (missingIndexes.Length == 0)
            return balances;

        await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        var retryBlocks = missingIndexes.Select(index => blockNumbers[index]).ToArray();
        var retryBalances = await endpoint.Rpc.GetBalanceBatch(address, retryBlocks, ct);
        if (retryBalances.Count != retryBlocks.Length)
            throw new ChainRpcException("RPC returned an incomplete historical-balance retry batch.", transient: true);
        var result = balances.ToArray();
        for (var index = 0; index < missingIndexes.Length; index++)
            result[missingIndexes[index]] = retryBalances[index];
        return result;
    }

    public async Task<IReadOnlyList<ResolvedTransfer>> ResolveIncomingTransfers(
        string address,
        AssetId asset,
        long lastBalanceBlock,
        long seenBlock,
        CancellationToken ct = default,
        BigInteger? targetAmount = null)
    {
        if (lastBalanceBlock >= seenBlock)
            return [];
        var from = Math.Max(1, lastBalanceBlock + 1);
        if (asset.IsNative)
        {
            if (targetAmount is { } amount && amount > BigInteger.Zero)
                return await ResolveNativeTransfersBackwards(address, from, seenBlock, amount, ct);

            var blockNumbers = Enumerable.Range(0, checked((int)(seenBlock - from + 1)))
                .Select(offset => from + offset).ToList();
            var blocks = await endpoint.Rpc.GetBlocksWithTransactionsBatch(blockNumbers, ct);
            return blocks.SelectMany(block => block.Transactions
                    .Where(tx => string.Equals(tx.To, address, StringComparison.OrdinalIgnoreCase))
                    .Select(tx => new ResolvedTransfer(tx.Hash, tx.Value)))
                .ToList();
        }

        var logs = await endpoint.Rpc.GetTransferLogs(
            from, seenBlock, [asset.ContractAddress!], [address], ct);
        return logs.Select(log => new ResolvedTransfer(log.TransactionHash, log.Value, log.LogIndex)).ToList();
    }

    private async Task<IReadOnlyList<ResolvedTransfer>> ResolveNativeTransfersBackwards(
        string address,
        long from,
        long through,
        BigInteger targetAmount,
        CancellationToken ct)
    {
        var transfers = new List<ResolvedTransfer>();
        var total = BigInteger.Zero;
        var batchEnd = through;
        while (batchEnd >= from)
        {
            var batchStart = Math.Max(from, batchEnd - ReverseLookupBatchSize + 1);
            var blockNumbers = Enumerable.Range(0, checked((int)(batchEnd - batchStart + 1)))
                .Select(offset => batchEnd - offset)
                .ToArray();
            var blocks = await endpoint.Rpc.GetBlocksWithTransactionsBatch(blockNumbers, ct);
            var blocksByNumber = blocks.ToDictionary(block => block.Number);
            if (blockNumbers.Any(number => !blocksByNumber.ContainsKey(number)))
                throw new ChainRpcException("RPC omitted a block required for reverse transaction lookup.", transient: true);

            foreach (var number in blockNumbers)
            foreach (var transaction in blocksByNumber[number].Transactions.Reverse())
            {
                if (!string.Equals(transaction.To, address, StringComparison.OrdinalIgnoreCase) ||
                    transaction.Value <= BigInteger.Zero)
                    continue;

                transfers.Add(new ResolvedTransfer(transaction.Hash, transaction.Value));
                total += transaction.Value;
                if (total >= targetAmount)
                    return transfers;
            }

            if (batchStart == from)
                break;
            batchEnd = batchStart - 1;
        }

        return transfers;
    }

    public async Task<TokenMetadata> GetTokenMetadata(string contract, CancellationToken ct = default)
    {
        var code = await endpoint.Rpc.GetCode(contract, BlockTag.Latest, ct);
        if (!addresses.HasCode(code))
            throw new ChainRpcException("No token contract is deployed at the configured address.");
        var decimals = SolidityAbi.DecodeUint(await endpoint.Rpc.Call(
            contract, SolidityAbi.Selector("decimals()"), BlockTag.Latest, ct));
        if (decimals > 77)
            throw new ChainRpcException("Token decimals exceed the supported range.");
        return new TokenMetadata((int)decimals);
    }
}
