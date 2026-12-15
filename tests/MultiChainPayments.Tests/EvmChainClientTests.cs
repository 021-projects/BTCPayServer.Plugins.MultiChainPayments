using System.Numerics;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;
using MultiChainPayments.Tests.TestDoubles;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class EvmChainClientTests
{
    private const string AddressA = "0x1111111111111111111111111111111111111111";
    private const string AddressB = "0x2222222222222222222222222222222222222222";
    private const string Token = "0x3333333333333333333333333333333333333333";
    private const string AddressC = "0x5555555555555555555555555555555555555555";

    [Fact]
    public async Task GetAccountKindsClassifiesEmptyDelegatedContractAndMalformedCode()
    {
        var rpc = new FakeEvmRpcClient();
        var requestedBlock = BlockTag.Latest;
        rpc.GetCodeBatchCall = (_, block, _) =>
        {
            requestedBlock = block;
            return Task.FromResult<IReadOnlyList<string?>>(
                ["0x", "0xef0100" + new string('a', 40), "0x6000", "0xef0100"]);
        };
        var client = CreateClient(rpc);

        var result = await client.GetAccountKinds(
            [AddressA, AddressB, Token, "0x4444444444444444444444444444444444444444"],
            TestContext.Current.CancellationToken);

        Assert.Equal(BlockTag.Latest, requestedBlock);
        Assert.Equal([AccountKind.Eoa, AccountKind.Delegated, AccountKind.Contract, AccountKind.Contract], result);
    }

    [Fact]
    public async Task ObserveBalancesUsesMulticallAndReportsObservedPosition()
    {
        var rpc = new FakeEvmRpcClient();
        var requestedBlock = BlockTag.Latest;
        rpc.GetCodeCall = (_, _, _) => Task.FromResult("0x01");
        rpc.CallCall = (_, calldata, block, _) =>
        {
            requestedBlock = block;
            var count = (int)new BigInteger(calldata.AsSpan(36, 32), isUnsigned: true, isBigEndian: true);
            return Task.FromResult(EncodeResults(
                Enumerable.Repeat(BigInteger.Parse("987654321"), count - 1).Append(new BigInteger(123))));
        };
        var client = CreateClient(rpc);
        var tokenAsset = AssetId.FungibleToken(Token, EvmAddressCodec.Instance);

        var observation = await client.ObserveBalances(
            [new BalanceRequest(AddressA, AssetId.Native), new BalanceRequest(AddressB, tokenAsset)],
            TestContext.Current.CancellationToken);

        Assert.Equal(2, observation.Balances.Count);
        Assert.All(observation.Balances, result => Assert.True(result.Balance.Success));
        Assert.All(observation.Balances,
            result => Assert.Equal(BigInteger.Parse("987654321"), result.Balance.Value));
        Assert.All(observation.Balances, result => Assert.Equal(123, result.Position));
        Assert.Equal(BlockTag.Latest, requestedBlock);
    }

    [Fact]
    public async Task FailedMulticallEntryRemainsAnUnsuccessfulBalance()
    {
        var rpc = new FakeEvmRpcClient
        {
            GetCodeCall = (_, _, _) => Task.FromResult("0x01")
        };
        rpc.CallCall = (_, calldata, _, _) =>
        {
            var count = (int)new BigInteger(calldata.AsSpan(36, 32), isUnsigned: true, isBigEndian: true);
            return Task.FromResult(EncodeResults(
                Enumerable.Repeat(BigInteger.One, count), failingIndex: 0));
        };
        var client = CreateClient(rpc);

        var result = await client.ObserveBalances(
            [new BalanceRequest(AddressA, AssetId.Native)], TestContext.Current.CancellationToken);

        Assert.Single(result.Balances);
        Assert.False(result.Balances[0].Balance.Success);
        Assert.Equal(BigInteger.Zero, result.Balances[0].Balance.Value);
    }

    [Fact]
    public async Task GetVaultUsageChecksNativeAndTrackedTokenBalances()
    {
        var rpc = new FakeEvmRpcClient();
        IReadOnlyList<CallRequest>? requestedCalls = null;
        rpc.CallBatchCall = (calls, _, _) =>
        {
            requestedCalls = calls;
            return Task.FromResult<IReadOnlyList<CallResult>>(calls.Select((_, index) =>
                new CallResult(true, EncodeUint(index is 0 or 5 ? BigInteger.One : BigInteger.Zero))).ToList());
        };
        var trackedTokens = new[]
        {
            AssetId.FungibleToken(Token, EvmAddressCodec.Instance),
            AssetId.FungibleToken("0x4444444444444444444444444444444444444444", EvmAddressCodec.Instance)
        };
        var client = CreateClient(rpc, trackedTokens);

        var result = await client.GetVaultUsage([AddressA, AddressB, AddressC], TestContext.Current.CancellationToken);

        Assert.Equal([true, true, false], result);
        Assert.NotNull(requestedCalls);
        Assert.Equal(
            [
                Multicall3.Address, Token, "0x4444444444444444444444444444444444444444",
                Multicall3.Address, Token, "0x4444444444444444444444444444444444444444",
                Multicall3.Address, Token, "0x4444444444444444444444444444444444444444"
            ],
            requestedCalls.Select(call => call.Target));
    }

    [Fact]
    public async Task GetVaultUsageIdentifiesFailedAssetAndCanExcludeIt()
    {
        var rpc = new FakeEvmRpcClient();
        rpc.CallBatchCall = (calls, _, _) => Task.FromResult<IReadOnlyList<CallResult>>(
            calls.Select(call => new CallResult(
                !string.Equals(call.Target, Token, StringComparison.OrdinalIgnoreCase),
                EncodeUint(BigInteger.One))).ToList());
        var token = AssetId.FungibleToken(Token, EvmAddressCodec.Instance);
        var client = CreateClient(rpc, [token]);

        var failure = await Assert.ThrowsAsync<AssetBalanceReadException>(() =>
            client.GetVaultUsage([AddressA], TestContext.Current.CancellationToken));

        Assert.Equal(token, failure.Asset);
        Assert.Equal(AddressA, Assert.Single(failure.Failures).Address);
        Assert.StartsWith("0x", failure.Failures[0].ErrorData);

        var usage = await client.GetVaultUsage(
            [AddressA], TestContext.Current.CancellationToken, new HashSet<AssetId> { token });

        Assert.Equal([true], usage);
    }

    [Fact]
    public async Task ScanIncomingFindsNativeTransactionsAndTokenLogs()
    {
        var rpc = new FakeEvmRpcClient();
        var scannedNativeBlocks = false;
        rpc.GetBlocksWithTransactionsBatchCall = (numbers, _) =>
        {
            scannedNativeBlocks = true;
            return Task.FromResult<IReadOnlyList<BlockInfo>>(numbers.Select(number =>
                new BlockInfo(number, $"block-{number}", "", 0,
                    number == 10 ? [new TxInfo("native-tx", AddressA, new BigInteger(7))] : [])).ToArray());
        };
        rpc.GetTransferLogsCall = (_, _, tokenAddresses, _, _) =>
        {
            Assert.Empty(tokenAddresses);
            return Task.FromResult<IReadOnlyList<TokenTransferLogInfo>>(
        [
            new(10, Token, AddressB, "token-tx"),
            new(10, Token, "0x5555555555555555555555555555555555555555", "other-tx"),
            ]);
        };
        var client = CreateClient(rpc, nativeDiscovery: NativeDepositDiscovery.BlockScan);
        var tokenAsset = AssetId.FungibleToken(Token, EvmAddressCodec.Instance);

        var results = await client.ScanIncoming(
            10, 11, new WatchedSet([
                new WatchedAsset(AddressA, AssetId.Native),
                new WatchedAsset(AddressB, tokenAsset)
            ]), TestContext.Current.CancellationToken);

        Assert.True(scannedNativeBlocks);
        Assert.Equal(2, results.Count);
        Assert.Contains(results, transfer => transfer.Address == AddressB && transfer.Asset == tokenAsset);
        Assert.Contains(results, transfer => transfer.Address == AddressA && transfer.Asset.IsNative);
    }

    [Fact]
    public async Task ScanIncomingSkipsNativeBlockFetchingForBalanceHistoryDiscovery()
    {
        var rpc = new FakeEvmRpcClient();
        var fetchedBlocks = false;
        rpc.GetBlocksWithTransactionsBatchCall = (_, _) =>
        {
            fetchedBlocks = true;
            return Task.FromResult<IReadOnlyList<BlockInfo>>([]);
        };
        var client = CreateClient(rpc, nativeDiscovery: NativeDepositDiscovery.BalanceHistory);

        var results = await client.ScanIncoming(
            10, 11, new WatchedSet([new WatchedAsset(AddressA, AssetId.Native)]),
            TestContext.Current.CancellationToken);

        Assert.Equal(NativeDepositDiscovery.BalanceHistory, client.Capabilities.NativeDiscovery);
        Assert.False(fetchedBlocks);
        Assert.Empty(results);
    }

    [Fact]
    public async Task LocateNativeTransferUsesBoundedBalanceHistoryProbes()
    {
        var rpc = new FakeEvmRpcClient();
        var probedBlocks = new List<long>();
        IReadOnlyList<long>? downloadedBlocks = null;
        rpc.GetBalanceBatchCall = (_, numbers, _) =>
        {
            probedBlocks.AddRange(numbers);
            return Task.FromResult<IReadOnlyList<BigInteger?>>(numbers
                .Select(number => number >= 2_000 ? new BigInteger(9) : BigInteger.Zero)
                .Select(balance => (BigInteger?)balance)
                .ToArray());
        };
        rpc.GetBlocksWithTransactionsBatchCall = (numbers, _) =>
        {
            downloadedBlocks = numbers;
            return Task.FromResult<IReadOnlyList<BlockInfo>>(numbers.Select(number =>
                new BlockInfo(number, $"block-{number}", "", 0,
                    number == 2_000 ? [new TxInfo("deposit-hash", AddressA, new BigInteger(9))] : [])).ToArray());
        };
        var client = CreateClient(rpc);

        var result = await client.LocateIncomingTransfers(
            AddressA, AssetId.Native, 0, 4_000, BigInteger.Zero, TestContext.Current.CancellationToken);

        Assert.Equal("deposit-hash", Assert.Single(result).TransactionHash);
        Assert.Equal([2_000L], downloadedBlocks);
        Assert.InRange(probedBlocks.Count, 1, 30);
    }

    [Fact]
    public async Task LocateNativeTransferAcceptsOnlyTopLevelValueWithinBalanceDelta()
    {
        var rpc = new FakeEvmRpcClient
        {
            GetBalanceBatchCall = (_, numbers, _) => Task.FromResult<IReadOnlyList<BigInteger?>>(
                numbers.Select(number => (BigInteger?)(number < 3 ? BigInteger.Zero : new BigInteger(5))).ToArray()),
            GetBlocksWithTransactionsBatchCall = (numbers, _) => Task.FromResult<IReadOnlyList<BlockInfo>>(
                numbers.Select(number => new BlockInfo(number, "", "", 0,
                    number == 3
                        ? [
                            new TxInfo("part-1", AddressA, new BigInteger(2)),
                            new TxInfo("part-2", AddressA, new BigInteger(3)),
                            new TxInfo("internal-only", AddressB, new BigInteger(100))
                        ]
                        : [])).ToArray())
        };

        var result = await CreateClient(rpc).LocateIncomingTransfers(
            AddressA, AssetId.Native, 0, 4, BigInteger.Zero, TestContext.Current.CancellationToken);

        Assert.Equal(["part-1", "part-2"], result.Select(transfer => transfer.TransactionHash));
    }

    [Fact]
    public async Task LocateNativeTransferDropsBlockWhoseTransactionsExceedItsBalanceDelta()
    {
        var rpc = new FakeEvmRpcClient
        {
            GetBalanceBatchCall = (_, numbers, _) => Task.FromResult<IReadOnlyList<BigInteger?>>(
                numbers.Select(number => (BigInteger?)(number < 3 ? BigInteger.Zero : new BigInteger(5))).ToArray()),
            GetBlocksWithTransactionsBatchCall = (numbers, _) => Task.FromResult<IReadOnlyList<BlockInfo>>(
                numbers.Select(number => new BlockInfo(number, "", "", 0,
                    number == 3
                        ? [
                            new TxInfo("part-1", AddressA, new BigInteger(3)),
                            new TxInfo("part-2", AddressA, new BigInteger(3))
                        ]
                        : [])).ToArray())
        };

        var result = await CreateClient(rpc).LocateIncomingTransfers(
            AddressA, AssetId.Native, 0, 4, BigInteger.Zero, TestContext.Current.CancellationToken);

        Assert.Empty(result);
    }

    [Fact]
    public async Task LocateNativeTransfersFindsSeveralDepositsAndIgnoresPartialSweeps()
    {
        var balances = new FakeEvmRpcClient
        {
            GetBalanceBatchCall = (_, numbers, _) => Task.FromResult<IReadOnlyList<BigInteger?>>(
                numbers.Select(number => (BigInteger?)(number >= 40 ? new BigInteger(7) :
                    number >= 20 ? new BigInteger(3) : BigInteger.Zero)).ToArray()),
            GetBlocksWithTransactionsBatchCall = (numbers, _) => Task.FromResult<IReadOnlyList<BlockInfo>>(
                numbers.Select(number => new BlockInfo(number, "", "", 0,
                    number == 20
                        ? [new TxInfo("first-deposit", AddressA, new BigInteger(3))]
                        : number == 40
                            ? [new TxInfo("second-deposit", AddressA, new BigInteger(4))]
                            : [])).ToArray())
        };
        var multiple = await CreateClient(balances).LocateIncomingTransfers(
            AddressA, AssetId.Native, 0, 100, BigInteger.Zero, TestContext.Current.CancellationToken);
        Assert.Equal(["first-deposit", "second-deposit"],
            multiple.Select(transfer => transfer.TransactionHash));

        var partialSweep = new FakeEvmRpcClient
        {
            GetBalanceBatchCall = (_, numbers, _) => Task.FromResult<IReadOnlyList<BigInteger?>>(
                numbers.Select(number => (BigInteger?)(number >= 8 ? new BigInteger(6) :
                    number >= 5 ? new BigInteger(10) : BigInteger.Zero)).ToArray()),
            GetBlocksWithTransactionsBatchCall = (numbers, _) => Task.FromResult<IReadOnlyList<BlockInfo>>(
                numbers.Select(number => new BlockInfo(number, "", "", 0,
                    number == 5 ? [new TxInfo("deposit-before-sweep", AddressA, new BigInteger(10))] : [])).ToArray())
        };
        var swept = await CreateClient(partialSweep).LocateIncomingTransfers(
            AddressA, AssetId.Native, 0, 10, BigInteger.Zero, TestContext.Current.CancellationToken);

        Assert.Equal("deposit-before-sweep", Assert.Single(swept).TransactionHash);
    }

    [Fact]
    public async Task LocateNativeTransfersUsesRetainedStatesAndCapsOldFallback()
    {
        var rpc = new FakeEvmRpcClient
        {
            GetBalanceBatchCall = (_, numbers, _) => Task.FromResult<IReadOnlyList<BigInteger?>>(numbers
                .Select(number => number == 0 ? (BigInteger?)null :
                    number < 50 ? BigInteger.Zero : number < 300 ? new BigInteger(5) : new BigInteger(8))
                .ToArray()),
            GetBlocksWithTransactionsBatchCall = (numbers, _) => Task.FromResult<IReadOnlyList<BlockInfo>>(
                numbers.Select(number => new BlockInfo(number, "", "", 0,
                    number == 50
                        ? [new TxInfo("old-deposit", AddressA, new BigInteger(5))]
                        : number == 300
                            ? [new TxInfo("recent-deposit", AddressA, new BigInteger(3))]
                            : [])).ToArray())
        };
        var result = await CreateClient(rpc).LocateIncomingTransfers(
            AddressA, AssetId.Native, 0, 400, BigInteger.Zero, TestContext.Current.CancellationToken);

        Assert.Equal("recent-deposit", Assert.Single(result).TransactionHash);
    }

    [Fact]
    public async Task LocateNativeTransfersBlockScansChangedOldRemainderWithinFallbackLimit()
    {
        var rpc = new FakeEvmRpcClient
        {
            GetBalanceBatchCall = (_, numbers, _) => Task.FromResult<IReadOnlyList<BigInteger?>>(numbers
                .Select(number => number == 0 ? (BigInteger?)null :
                    number < 100 ? BigInteger.Zero : new BigInteger(5))
                .ToArray()),
            GetBlocksWithTransactionsBatchCall = (numbers, _) => Task.FromResult<IReadOnlyList<BlockInfo>>(
                numbers.Select(number => new BlockInfo(number, "", "", 0,
                    number == 100 ? [new TxInfo("old-but-small-gap", AddressA, new BigInteger(5))] : [])).ToArray())
        };

        var result = await CreateClient(rpc).LocateIncomingTransfers(
            AddressA, AssetId.Native, 0, 250, BigInteger.Zero, TestContext.Current.CancellationToken);

        Assert.Equal("old-but-small-gap", Assert.Single(result).TransactionHash);
    }

    [Fact]
    public async Task LocateNativeTransfersTreatsUnavailableThroughStateAsTransient()
    {
        var rpc = new FakeEvmRpcClient
        {
            GetBalanceBatchCall = (_, numbers, _) => Task.FromResult<IReadOnlyList<BigInteger?>>(numbers
                .Select(number => number == 10 ? (BigInteger?)null : BigInteger.Zero)
                .ToArray())
        };

        var exception = await Assert.ThrowsAsync<ChainRpcException>(() =>
            CreateClient(rpc).LocateIncomingTransfers(
                AddressA, AssetId.Native, 0, 10, BigInteger.Zero, TestContext.Current.CancellationToken));

        Assert.True(exception.Transient);
    }

    [Fact]
    public async Task LocateNativeTransferFallsBackToSmallBlockScanWhenStartStateIsPruned()
    {
        var initialReads = 0;
        IReadOnlyList<long>? scannedBlocks = null;
        var rpc = new FakeEvmRpcClient
        {
            GetBalanceBatchCall = (_, numbers, _) =>
            {
                if (numbers.Contains(0))
                {
                    initialReads++;
                    return Task.FromResult<IReadOnlyList<BigInteger?>>(numbers
                        .Select(number => number == 0 ? (BigInteger?)null : new BigInteger(5))
                        .ToArray());
                }
                return Task.FromResult<IReadOnlyList<BigInteger?>>(numbers
                    .Select(number => number == 99 ? BigInteger.Zero :
                        number == 100 ? new BigInteger(5) : (BigInteger?)null)
                    .ToArray());
            },
            GetBlocksWithTransactionsBatchCall = (numbers, _) =>
            {
                scannedBlocks = numbers;
                return Task.FromResult<IReadOnlyList<BlockInfo>>(numbers.Select(number =>
                    new BlockInfo(number, "", "", 0,
                        number == 100 ? [new TxInfo("fallback-hash", AddressA, new BigInteger(5))] : [])).ToArray());
            }
        };

        var result = await CreateClient(rpc).LocateIncomingTransfers(
            AddressA, AssetId.Native, 0, 100, BigInteger.Zero, TestContext.Current.CancellationToken);

        Assert.Equal("fallback-hash", Assert.Single(result).TransactionHash);
        Assert.Equal(2, initialReads);
        Assert.Equal(Enumerable.Range(1, 100).Select(number => (long)number), scannedBlocks);
    }

    [Fact]
    public async Task ResolveNativeTransfersScansOnlyBlocksSinceTheLastBalanceRead()
    {
        IReadOnlyList<long>? requestedBlocks = null;
        var rpc = new FakeEvmRpcClient
        {
            GetBlocksWithTransactionsBatchCall = (numbers, _) =>
            {
                requestedBlocks = numbers;
                return Task.FromResult<IReadOnlyList<BlockInfo>>(numbers.Select(number =>
                    new BlockInfo(number, $"block-{number}", "", 0,
                        number == 100 ? [new TxInfo("only-match", AddressA)] : [])).ToList());
            }
        };
        var client = CreateClient(rpc);

        var result = await client.ResolveIncomingTransfers(
            AddressA, AssetId.Native, 98, 100, TestContext.Current.CancellationToken);

        Assert.Equal("only-match", Assert.Single(result).TransactionHash);
        Assert.Equal([99L, 100L], requestedBlocks);
    }

    [Fact]
    public async Task ResolveNativeTransfersReturnsAllMatches()
    {
        var rpc = new FakeEvmRpcClient
        {
            GetBlocksWithTransactionsBatchCall = (numbers, _) =>
                Task.FromResult<IReadOnlyList<BlockInfo>>(numbers.Select(number =>
                    new BlockInfo(number, "", "", 0, [new TxInfo($"tx-{number}", AddressA)])).ToList())
        };

        var result = await CreateClient(rpc).ResolveIncomingTransfers(
            AddressA, AssetId.Native, 10, 12, TestContext.Current.CancellationToken);

        Assert.Equal(["tx-11", "tx-12"], result.Select(transfer => transfer.TransactionHash));
    }

    [Fact]
    public async Task ResolveNativeTransfersSearchesBackwardsInBatchesAndStopsAtTargetAmount()
    {
        var requests = new List<long[]>();
        var rpc = new FakeEvmRpcClient
        {
            GetBlocksWithTransactionsBatchCall = (numbers, _) =>
            {
                requests.Add(numbers.ToArray());
                return Task.FromResult<IReadOnlyList<BlockInfo>>(numbers.Select(number =>
                    new BlockInfo(number, "", "", 0, number switch
                    {
                        85 => [new TxInfo("target", AddressA, new BigInteger(100))],
                        84 => [new TxInfo("older", AddressA, new BigInteger(10))],
                        _ => []
                    })).ToList());
            }
        };

        var result = await CreateClient(rpc).ResolveIncomingTransfers(
            AddressA, AssetId.Native, 80, 100, TestContext.Current.CancellationToken,
            targetAmount: 100);

        Assert.Equal(2, requests.Count);
        Assert.Equal(Enumerable.Range(0, 10).Select(offset => 100L - offset), requests[0]);
        Assert.Equal(Enumerable.Range(0, 10).Select(offset => 90L - offset), requests[1]);
        Assert.Equal("target", Assert.Single(result).TransactionHash);
    }

    [Fact]
    public async Task ResolveTokenTransfersUsesOneRecipientFilteredLogQuery()
    {
        var rpc = new FakeEvmRpcClient
        {
            GetTransferLogsCall = (from, to, contracts, recipients, _) =>
            {
                Assert.Equal(31, from);
                Assert.Equal(40, to);
                Assert.Equal([Token], contracts);
                Assert.Equal([AddressA], recipients);
                return Task.FromResult<IReadOnlyList<TokenTransferLogInfo>>(
                    [new TokenTransferLogInfo(40, Token, AddressA, "token-match")]);
            }
        };

        var token = AssetId.FungibleToken(Token, EvmAddressCodec.Instance);
        var result = await CreateClient(rpc).ResolveIncomingTransfers(
            AddressA, token, 30, 40, TestContext.Current.CancellationToken);

        Assert.Equal("token-match", Assert.Single(result).TransactionHash);
    }

    [Fact]
    public async Task ResolveNativeTransfersReturnsEmptyWhenNoTransactionMatches()
    {
        var requested = new List<long>();
        var rpc = new FakeEvmRpcClient
        {
            GetBlocksWithTransactionsBatchCall = (numbers, _) =>
            {
                requested.AddRange(numbers);
                return Task.FromResult<IReadOnlyList<BlockInfo>>(numbers.Select(number =>
                    new BlockInfo(number, "", "", 0, [])).ToList());
            }
        };

        var result = await CreateClient(rpc).ResolveIncomingTransfers(
            AddressA, AssetId.Native, 7, 10, TestContext.Current.CancellationToken);

        Assert.Empty(result);
        Assert.Equal([8L, 9L, 10L], requested);
    }

    [Fact]
    public async Task ScanIncomingReturnsEmptyForAnEmptyRangeWithoutCallingRpc()
    {
        var rpc = new FakeEvmRpcClient();
        var client = CreateClient(rpc);

        var result = await client.ScanIncoming(
            11, 10,
            new WatchedSet([new WatchedAsset(AddressA, AssetId.Native)]),
            TestContext.Current.CancellationToken);

        Assert.Empty(result);
    }

    [Fact]
    public async Task ScanIncomingHalvesRangeForLogQueryLimitErrors()
    {
        var ranges = new List<(long From, long To)>();
        var rpc = new FakeEvmRpcClient
        {
            GetTransferLogsCall = (from, to, _, _, _) =>
            {
                ranges.Add((from, to));
                if (to - from > 1)
                    throw new RpcLogQueryLimitException("block range is too large");
                return Task.FromResult<IReadOnlyList<TokenTransferLogInfo>>(
                    Enumerable.Range((int)from, (int)(to - from + 1))
                        .Select(block => new TokenTransferLogInfo(block, Token, AddressA, $"tx-{block}"))
                        .ToList());
            }
        };
        var token = AssetId.FungibleToken(Token, EvmAddressCodec.Instance);
        var client = CreateClient(rpc);

        var result = await client.ScanIncoming(
            10, 13, new WatchedSet([new WatchedAsset(AddressA, token)]),
            TestContext.Current.CancellationToken);

        Assert.Equal([(10L, 13L), (10L, 11L), (12L, 13L)], ranges);
        Assert.Equal(4, result.Count);
    }

    [Fact]
    public async Task ScanIncomingHalvesRecipientChunksForAddressAndTopicLimitErrors()
    {
        var addresses = new[]
        {
            AddressA, AddressB, AddressC,
            "0x6666666666666666666666666666666666666666",
            "0x7777777777777777777777777777777777777777"
        };
        var chunkSizes = new List<int>();
        var rpc = new FakeEvmRpcClient
        {
            GetTransferLogsCall = (_, _, _, recipients, _) =>
            {
                chunkSizes.Add(recipients.Count);
                if (recipients.Count > 2)
                    throw new RpcLogRecipientLimitException(
                        "exceed max addresses or topics per search position: eth_getLogs");
                return Task.FromResult<IReadOnlyList<TokenTransferLogInfo>>(recipients
                    .Select(recipient => new TokenTransferLogInfo(10, Token, recipient, $"tx-{recipient}"))
                    .ToList());
            }
        };
        var token = AssetId.FungibleToken(Token, EvmAddressCodec.Instance);
        var watched = new WatchedSet(addresses.Select(address => new WatchedAsset(address, token)).ToArray());

        var result = await CreateClient(rpc).ScanIncoming(10, 10, watched, TestContext.Current.CancellationToken);

        Assert.Equal([5, 2, 3, 1, 2], chunkSizes);
        Assert.Equal(addresses.Order(), result.Select(transfer => transfer.Address).Order());
    }

    private static EvmChainClient CreateClient(
        FakeEvmRpcClient rpc,
        IReadOnlyList<AssetId>? trackedTokens = null,
        NativeDepositDiscovery nativeDiscovery = NativeDepositDiscovery.BalanceHistory)
    {
        var endpoint = new EvmEndpoint(rpc, new ChainReader(rpc, new Multicall3(rpc)));
        return new EvmChainClient(
            BuiltInChains.Ethereum, endpoint, EvmAddressCodec.Instance,
            BuiltInChains.Ethereum.NetworkId,
            nativeDiscovery, trackedTokens);
    }

    [Fact]
    public async Task GetHeadUsesOneLatestBlockRequest()
    {
        var getBlockCalls = 0;
        var rpc = new FakeEvmRpcClient
        {
            BlockNumberCall = _ => throw new InvalidOperationException("eth_blockNumber must not be used."),
            GetBlockCall = (block, full, _) =>
            {
                Assert.Null(block.Number);
                Assert.False(full);
                getBlockCalls++;
                return Task.FromResult<BlockInfo?>(new BlockInfo(123, "head", "", 0, []));
            }
        };

        var head = await CreateClient(rpc).GetHead(TestContext.Current.CancellationToken);

        Assert.Equal(new HeadInfo(123, "head"), head);
        Assert.Equal(1, getBlockCalls);
    }

    private static byte[] EncodeUint(BigInteger value)
    {
        var valueBytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        var result = new byte[32];
        valueBytes.CopyTo(result, result.Length - valueBytes.Length);
        return result;
    }

    private static string EncodeResults(IEnumerable<BigInteger> values, int? failingIndex = null)
    {
        var data = values.Select((value, index) =>
        {
            var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
            var payload = new byte[32];
            bytes.CopyTo(payload, 32 - bytes.Length);
            return (Success: index != failingIndex, Payload: payload);
        }).ToList();
        var offsets = new List<byte[]>();
        var elements = new List<byte[]>();
        var cursor = data.Count * 32;
        foreach (var item in data)
        {
            offsets.Add(SolidityAbi.Word(cursor));
            var element = SolidityAbi.Concat(
                SolidityAbi.Word(item.Success),
                SolidityAbi.Word(64),
                SolidityAbi.Word(item.Payload.Length),
                item.Payload);
            elements.Add(element);
            cursor += element.Length;
        }

        return SolidityAbi.ToHex(SolidityAbi.Concat(
            SolidityAbi.Word(32),
            SolidityAbi.Word(data.Count),
            SolidityAbi.Concat([.. offsets]),
            SolidityAbi.Concat([.. elements])));
    }
}
