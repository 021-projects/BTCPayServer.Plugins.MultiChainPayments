using System.Numerics;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using MultiChainPayments.Tests.TestDoubles;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class TestInfrastructureTests
{
    [Fact]
    public async Task FakeInvoiceGatewaySupportsIdempotentWritesAndInvoiceQueries()
    {
        var ct = TestContext.Current.CancellationToken;
        var gateway = new FakeInvoiceGateway();
        gateway.AddInvoice(new InvoiceSnapshot(
            "invoice", "store", InvoiceStatus.Processing, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddDays(1), default, [])
        {
            RequiredConfirmations = 0
        });
        gateway.AddMonitored("store", "invoice");
        var paymentData = new VaultPaymentData { Address = "address", Asset = "native", Amount = "100" };

        await using var session = await gateway.LoadForWrites(["invoice"], ct);
        Assert.True(await session.AddPayment(
            "invoice", "payment", PaymentStatus.Processing, DateTimeOffset.UtcNow, paymentData, ct));
        Assert.False(await session.AddPayment(
            "invoice", "payment", PaymentStatus.Processing, DateTimeOffset.UtcNow, paymentData, ct));

        var invoice = (await gateway.Load(["invoice"], ct))["invoice"];
        Assert.Single(invoice.Payments);
        Assert.Equal(("store", "invoice"), Assert.Single(await gateway.GetMonitoredInvoices(TimeSpan.FromDays(1), ct)));
    }

    [Fact]
    public async Task FakeChainControlsTipObservationsReorgsAndRejectsHistoricalReads()
    {
        var ct = TestContext.Current.CancellationToken;
        var simulator = new ChainSimulator { Head = 100, HeadHash = "head-a" };
        var asset = BTCPayServer.Plugins.MultiChainPayments.Chains.AssetId.Native;
        simulator.SetBlockHash(99, "block-a");
        simulator.SetBalance("account", asset, 3);

        var initial = await simulator.GetHead(ct);
        simulator.HeadHash = "head-b";
        simulator.SetBlockHash(99, "block-b");
        var reorganized = await simulator.GetHead(ct);
        var observation = await simulator.ObserveBalances(
            [new BTCPayServer.Plugins.MultiChainPayments.Rpc.BalanceRequest("account", asset)], ct);

        Assert.Equal("head-a", initial.Hash);
        Assert.Equal("head-b", reorganized.Hash);
        Assert.Equal("block-b", (await simulator.GetBlockHashes([99], ct))[99]);
        Assert.Equal(new BigInteger(3), Assert.Single(observation.Balances).Balance.Value);
        Assert.Equal(100, Assert.Single(observation.Balances).Position);
        await Assert.ThrowsAsync<BTCPayServer.Plugins.MultiChainPayments.Chains.Common.ChainRpcException>(
            () => simulator.ReadBalanceAtBlock("account", asset, 99, ct));

        simulator.Latency = TimeSpan.FromSeconds(1);
        simulator.Failure = operation => operation == "GetHead" ? new InvalidOperationException("simulated failure") : null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => simulator.GetHead(ct));
    }

    [Fact]
    public async Task FakeChainModelsLagAndASeparateStampForEveryObservationRequest()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = new FakeChain
        {
            Head = 100,
            HeadHash = "head-100",
            HeadLagBlocks = 3,
            ObservationPosition = (_, index) => 97 + index
        };
        var asset = BTCPayServer.Plugins.MultiChainPayments.Chains.AssetId.Native;

        Assert.Equal(new HeadInfo(97, "block-97"), await chain.GetHead(ct));
        var observation = await chain.ObserveBalances(
        [
            new BTCPayServer.Plugins.MultiChainPayments.Rpc.BalanceRequest("first", asset),
            new BTCPayServer.Plugins.MultiChainPayments.Rpc.BalanceRequest("second", asset)
        ], ct);

        Assert.Equal([97L, 98L], observation.Balances.Select(balance => balance.Position));
    }

    [Fact]
    public async Task FakeChainTracksReceivedFeeTokenAmountAndSweepBalance()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = new FakeChain();
        var asset = BTCPayServer.Plugins.MultiChainPayments.Chains.AssetId.FungibleToken(
            "0x1111111111111111111111111111111111111111",
            BTCPayServer.Plugins.MultiChainPayments.Chains.Evm.EvmAddressCodec.Instance);
        chain.AddFeeOnTransferIncoming(1, "vault", asset, "tx-fee", 100, 95, 4);
        chain.AddSweep("vault", asset, 5);

        var transfer = Assert.Single(await chain.ScanIncoming(
            1, 1, new WatchedSet([new WatchedAsset("vault", asset)]), ct));
        var balance = Assert.Single((await chain.ObserveBalances(
            [new BTCPayServer.Plugins.MultiChainPayments.Rpc.BalanceRequest("vault", asset)], ct)).Balances);

        Assert.Equal(new BigInteger(95), transfer.Value);
        Assert.Equal(4, transfer.TransferIndex);
        Assert.Equal(new BigInteger(90), balance.Balance.Value);
    }
}
