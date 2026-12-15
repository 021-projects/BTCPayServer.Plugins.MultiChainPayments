using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Tvm;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MultiChainPayments.Tests.TestDoubles;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class TvmPrimitiveTests
{
    [Fact]
    public void AddressCodecValidatesAndCanonicalizesBase58CheckAddresses()
    {
        var codec = TvmAddressCodec.Instance;
        var zero = codec.ZeroAddress;

        Assert.True(codec.TryParse($" {zero} ", out var canonical, out _));
        Assert.Equal(zero, canonical);
        Assert.Equal(EvmAddressCodec.Instance.ZeroAddress[2..], codec.ToHex(zero));
        Assert.True(codec.IsZero(canonical));
        Assert.False(codec.TryParseWallet(zero, out _, out var zeroError));
        Assert.Contains("zero address", zeroError);

        var invalidChecksum = zero[..^1] + (zero[^1] == '1' ? '2' : '1');
        Assert.False(codec.TryParse(invalidChecksum, out _, out var checksumError));
        Assert.Contains("Base58Check", checksumError);
        Assert.False(codec.TryParse("0x0000000000000000000000000000000000000000", out _, out _));
        Assert.False(codec.TryParse(new string('T', 10_000), out _, out _));
    }

    [Fact]
    public void AddressCodecConvertsOnlyTheTwentyBytePayload()
    {
        var codec = TvmAddressCodec.Instance;
        const string evmAddress = "0x52908400098527886e0f7030069857d2e4169ee7";

        var tvmAddress = codec.FromHex(evmAddress);

        Assert.StartsWith("T", tvmAddress);
        Assert.True(codec.TryParse(tvmAddress, out var canonical, out _));
        Assert.Equal(tvmAddress, canonical);
        Assert.Equal(evmAddress[2..], codec.ToHex(tvmAddress));
        Assert.Throws<FormatException>(() => codec.FromHex("0x1234"));
    }

    [Fact]
    public void Create2DeriverUsesEvmSaltCalculationAndTvmAddressPrefix()
    {
        var codec = TvmAddressCodec.Instance;
        var deriver = new Create2Deriver(0x41, codec);
        string receiver = TvmAddressCodec.Instance.ZeroAddress;
        string factory = TvmAddressCodec.Instance.ZeroAddress;
        const string initCodeHash = "0xbc36789e7a1e281436464229828f817d6612f7b477d66591ff96a9e064bcc98a";
        var deployment = new VaultDeployment(factory, initCodeHash);

        var tvmAddress = deriver.Predict(deployment, receiver, 0);
        var evmAddress = new Create2Deriver(0xff, EvmAddressCodec.Instance).Predict(
            new VaultDeployment("0x" + codec.ToHex(factory), initCodeHash),
            "0x" + codec.ToHex(receiver),
            0);
        var range = deriver.PredictRange(deployment, receiver, long.MaxValue - 2, 3);

        Assert.Equal("TKEerhofQTEicnAHg9HWdsMzm1mA6dBDwM", tvmAddress);
        Assert.NotEqual(evmAddress[2..], codec.ToHex(tvmAddress));
        Assert.Equal(3, range.Count);
        Assert.Equal(deriver.Predict(deployment, receiver, long.MaxValue - 2), range[0]);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => deriver.Predict(deployment, receiver, -1));
        Assert.Throws<ArgumentException>(() =>
            deriver.Predict(new VaultDeployment(factory, "0x01"), receiver, 0));
    }

    [Fact]
    public async Task FamilyBuildsNativeLinksAndCreatesAnEvmCompatibleTvmClient()
    {
        var chain = BuiltInChains.Tron;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BTCPAY_MCPAY_CHAINS"] = "tron"
            })
            .Build();
        var registry = ChainRegistry.From(configuration);
        var tokens = new FungibleTokenCatalog(
            new FakeFungibleTokenStore(), registry, NullLogger<FungibleTokenCatalog>.Instance);
        var options = new ChainOptionsRegistry([ChainOptions.From(configuration, chain)]);
        var rpc = new FakeEvmRpcClient
        {
            ChainIdCall = _ => Task.FromResult(new BigInteger(728126428)),
            GetCodeCall = (_, _, _) => Task.FromResult("0x01"),
            GetCodeBatchCall = (addresses, _, _) =>
                Task.FromResult<IReadOnlyList<string?>>(addresses.Select(_ => "0x01").ToArray()),
            BlockNumberCall = _ => Task.FromResult(10L),
            CallCall = (_, calldata, _, _) =>
            {
                var count = (int)new BigInteger(calldata.AsSpan(36, 32), isUnsigned: true, isBigEndian: true);
                var values = count == 3
                    ? new BigInteger[] { BigInteger.One, new BigInteger(7), new BigInteger(10) }
                    : Enumerable.Repeat(BigInteger.One, count);
                return Task.FromResult(EncodeAggregateResults(values));
            }
        };
        var endpoint = new EvmEndpoint(rpc, new ChainReader(rpc, new Multicall3(rpc)));
        var endpoints = new StaticEndpointFactory(endpoint);
        var family = new TvmFamily(endpoints, tokens, options);

        Assert.Equal(ChainFamily.Tvm, family.Family);
        Assert.Same(TvmAddressCodec.Instance, family.Addresses);
        Assert.True(family.TxHashes.IsValid(new string('a', 64)));
        Assert.True(family.TxHashes.IsValid("0x" + new string('a', 64)));
        var native = new AssetDescriptor(
            chain.Key,
            AssetId.Native,
            chain.Native.Code,
            chain.Native.Name,
            chain.Native.Symbol,
            chain.PaymentMethodIdFor(chain.Native.Code),
            chain.Native.InvoiceDivisibility,
            chain.Native.Decimals,
            null);
        Assert.Equal($"tron:{TvmAddressCodec.Instance.ZeroAddress}?amount=1",
            family.Links.Build(chain, native, TvmAddressCodec.Instance.ZeroAddress, null, BigInteger.One));
        var client = Assert.IsType<TvmChainClient>(family.CreateClient(chain, new Uri("https://rpc.example")));
        await client.VerifyNetwork();
        Assert.Equal("0x" + TvmAddressCodec.Instance.ToHex(TvmFamily.TronMulticall3Address),
            endpoints.MulticallAddress);
    }

    [Fact]
    public async Task ChainClientTranslatesTvmAddressesAtTheEvmRpcBoundary()
    {
        var codec = TvmAddressCodec.Instance;
        var wallet = codec.FromHex("0x52908400098527886e0f7030069857d2e4169ee7");
        var contract = codec.FromHex("0x3333333333333333333333333333333333333333");
        var walletHex = "0x" + codec.ToHex(wallet);
        var contractHex = "0x" + codec.ToHex(contract);
        var requestedBlocks = new List<long>();
        var rpc = new FakeEvmRpcClient
        {
            GetCodeCall = (_, _, _) => Task.FromResult("0x01"),
            BlockNumberCall = _ => Task.FromResult(10L),
            GetBlocksWithTransactionsBatchCall = (numbers, _) =>
            {
                requestedBlocks.AddRange(numbers);
                return Task.FromResult<IReadOnlyList<BlockInfo>>(numbers.Select(number =>
                    new BlockInfo(number, "", "", 0, number == 9
                        ? [new TxInfo("0x" + new string('a', 64), walletHex, new BigInteger(100))]
                        : [])).ToList());
            },
            GetCodeBatchCall = (addresses, _, _) =>
            {
                Assert.Equal([walletHex], addresses);
                return Task.FromResult<IReadOnlyList<string?>>(["0x6000"]);
            },
            GetTransferLogsCall = (_, _, tokenAddresses, recipients, _) =>
            {
                Assert.Empty(tokenAddresses);
                Assert.Equal([walletHex], recipients);
                return Task.FromResult<IReadOnlyList<TokenTransferLogInfo>>(
                    [new TokenTransferLogInfo(10, contractHex, walletHex, "0x" + new string('a', 64), 3, 5)]);
            },
            CallBatchCall = (calls, _, _) =>
            {
                Assert.Equal(contractHex, calls[1].Target);
                Assert.Equal(walletHex, SolidityAbi.ReadAddress(calls[1].Data, 4));
                return Task.FromResult<IReadOnlyList<CallResult>>(
                    [new CallResult(true, SolidityAbi.Word(BigInteger.One)),
                     new CallResult(true, SolidityAbi.Word(new BigInteger(7))),
                     new CallResult(true, SolidityAbi.Word(new BigInteger(10)))]);
            },
            CallCall = (_, calldata, _, _) =>
            {
                var count = (int)new BigInteger(calldata.AsSpan(36, 32), isUnsigned: true, isBigEndian: true);
                return Task.FromResult(EncodeAggregateResults(
                    new BigInteger[] { BigInteger.One, new BigInteger(7), new BigInteger(10) }.Take(count)));
            }
        };
        var endpoint = new EvmEndpoint(rpc, new ChainReader(rpc, new Multicall3(rpc)));
        var evm = new EvmChainClient(
            BuiltInChains.Tron, endpoint, EvmAddressCodec.Instance,
            BuiltInChains.Tron.NetworkId,
            NativeDepositDiscovery.BlockScan);
        var client = new TvmChainClient(evm, codec);
        var token = AssetId.FungibleToken(contract, codec);

        var kinds = await client.GetAccountKinds([wallet]);
        var observation = await client.ObserveBalances(
            [new BalanceRequest(wallet, AssetId.Native), new BalanceRequest(wallet, token)]);
        var transfers = await client.ScanIncoming(
            10,
            10,
            new WatchedSet([new WatchedAsset(wallet, token)]));
        var resolved = await client.ResolveIncomingTransfers(
            wallet,
            AssetId.Native,
            8,
            10,
            TestContext.Current.CancellationToken,
            targetAmount: 100);

        Assert.Equal(AccountKind.Contract, Assert.Single(kinds));
        Assert.Equal([BigInteger.One, new BigInteger(7)],
            observation.Balances.Select(balance => balance.Balance.Value));
        Assert.All(observation.Balances, balance => Assert.Equal(10, balance.Position));
        Assert.Equal(NativeDepositDiscovery.BlockScan, client.Capabilities.NativeDiscovery);
        var transfer = Assert.Single(transfers);
        Assert.Equal(wallet, transfer.Address);
        Assert.Equal(token, transfer.Asset);
        Assert.Equal(new string('a', 64), transfer.TransactionHash);
        Assert.Equal(3, transfer.TransferIndex);
        Assert.Equal([10L, 9L], requestedBlocks);
        Assert.Equal(new string('a', 64), Assert.Single(resolved).TransactionHash);
    }

    private static string EncodeAggregateResults(IEnumerable<BigInteger> values)
    {
        var items = values.Select(value =>
        {
            var data = SolidityAbi.Word(value);
            return SolidityAbi.Concat(SolidityAbi.Word(true), SolidityAbi.Word(64),
                SolidityAbi.Word(data.Length), data);
        }).ToArray();
        var offsets = new List<byte[]>();
        var cursor = items.Length * 32;
        foreach (var item in items)
        {
            offsets.Add(SolidityAbi.Word(cursor));
            cursor += item.Length;
        }

        return SolidityAbi.ToHex(SolidityAbi.Concat(
            SolidityAbi.Word(32),
            SolidityAbi.Word(items.Length),
            SolidityAbi.Concat(offsets.ToArray()),
            SolidityAbi.Concat(items)));
    }

    private sealed class StaticEndpointFactory(EvmEndpoint endpoint) : IEvmEndpointFactory
    {
        public string? MulticallAddress { get; private set; }

        public EvmEndpoint Create(
            Uri rpcUrl,
            int multicallChunkSize,
            IReadOnlyList<KeyValuePair<string, string>>? rpcHeaders = null) => endpoint;

        public EvmEndpoint Create(
            Uri rpcUrl,
            int multicallChunkSize,
            string multicallAddress,
            IReadOnlyList<KeyValuePair<string, string>>? rpcHeaders = null)
        {
            MulticallAddress = multicallAddress;
            return endpoint;
        }
    }
}
