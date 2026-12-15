using System.Numerics;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;
using MultiChainPayments.Tests.TestDoubles;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class FakeTvmFamilyContractTests
{
    private static readonly ChainDescriptor Chain = new(
        new ChainKey("fake-tvm"),
        "Fake TVM",
        ChainFamily.Tvm,
        728126428,
        new NativeAsset("FTM", "Fake Token", "F", 6, 6, "", null),
        new ChainTiming(TimeSpan.FromSeconds(3), 2),
        "https://explorer.example/tx/{0}",
        "FakeTvm",
        new VaultDeployment("", "opaque-hash"));

    [Fact]
    public void FakeFamilyUsesBase58AddressesAndNonEvmTransactionHashes()
    {
        var family = new FakeTvmFamily();
        const string receiver = "T111111111111111111111111111111111";
        const string factory = "T222222222222222222222222222222222";

        var deployment = new VaultDeployment(factory, "opaque-hash");
        var first = family.Vaults.Predict(deployment, receiver, 10);
        var range = family.Vaults.PredictRange(deployment, receiver, 10, 3);

        Assert.StartsWith("T", first);
        Assert.DoesNotContain("0x", first, StringComparison.OrdinalIgnoreCase);
        Assert.True(family.Addresses.TryParse(first, out var canonical, out _));
        Assert.Equal(first, canonical);
        Assert.Equal(3, range.Count);
        Assert.Equal(first, range[0]);
        Assert.True(family.TxHashes.IsValid("TX" + new string('a', 64)));
        Assert.False(family.TxHashes.IsValid("0x" + new string('a', 64)));
        Assert.Equal(BigInteger.One, BaseUnitConverter.ToUnitsCeiling(0.000001m, Chain.Native.Decimals));
    }

    [Fact]
    public async Task FakeClientImplementsGenericBalanceAndScanSemantics()
    {
        var simulator = new ChainSimulator { Head = 55, HeadHash = "head-55" };
        var family = new FakeTvmFamily(simulator);
        var client = family.CreateClient(Chain, new Uri("https://tvm.example/rpc"));
        const string address = "T111111111111111111111111111111111";
        simulator.SetBalance(address, AssetId.Native, 123456);
        simulator.AddIncoming(new IncomingTransfer(54, address, AssetId.Native));

        var ct = TestContext.Current.CancellationToken;
        var head = await client.GetHead(ct);
        var observation = await client.ObserveBalances([new BalanceRequest(address, AssetId.Native)], ct);
        var incoming = await client.ScanIncoming(
            54, 54, new WatchedSet([new WatchedAsset(address, AssetId.Native)]), ct);

        Assert.Equal(new HeadInfo(55, "head-55"), head);
        Assert.Equal(new BigInteger(123456), Assert.Single(observation.Balances).Balance.Value);
        Assert.Equal(55, observation.Balances[0].Position);
        Assert.Equal(54, Assert.Single(incoming).BlockNumber);
    }

    [Fact]
    public void TestChainDescriptorUsesGenericFamilyAndLinks()
    {
        var family = new FakeTvmFamily();
        var registry = new ChainFamilyRegistry([family]);
        var asset = new AssetDescriptor(
            Chain.Key, AssetId.Native, Chain.Native.Code, Chain.Native.Name, Chain.Native.Symbol,
            Chain.PaymentMethodIdFor(Chain.Native.Code), Chain.Native.InvoiceDivisibility,
            Chain.Native.Decimals, null);
        const string address = "T111111111111111111111111111111111";

        Assert.Equal(ChainFamily.Tvm, registry.Get(Chain).Family);
        Assert.Equal("tvm:728126428/T111111111111111111111111111111111?amount=1",
            family.Links.Build(
                Chain, asset, address,
                Chain.NetworkId, BigInteger.One));
    }
}
