using System.Numerics;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MultiChainPayments.Tests.TestDoubles;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class BalanceReconcilerTests
{
    private const string AddressA = "0x1111111111111111111111111111111111111111";
    private const string AddressB = "0x2222222222222222222222222222222222222222";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-30T00:00:00Z");
    private const string Tx1 = "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Tx2 = "0xbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public async Task FirstAndSecondDepositsAreCreditedOnceAndSweepDoesNotDeletePayments()
    {
        var fixture = CreateFixture();
        await fixture.AddWatch(AddressA);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        await fixture.Run(AddressA, new HeadInfo(99, "hash-99"));
        fixture.Chain.SetBlockHash(100, "hash-100");
        fixture.Chain.SetBalance(AddressA, AssetId.Native, 100);
        fixture.Chain.SetTransactionHashes(AddressA, AssetId.Native, Tx1);
        await fixture.Run(AddressA, new HeadInfo(100, "hash-100"));
        await fixture.Run(AddressA, new HeadInfo(100, "hash-100"));

        var afterFirst = fixture.InvoiceFromGateway();
        Assert.Single(afterFirst.Payments);
        Assert.Equal("100", afterFirst.Payments[0].Data.Amount);

        fixture.Chain.SetBalance(AddressA, AssetId.Native, 150);
        fixture.Chain.SetTransactionHashes(AddressA, AssetId.Native, Tx2);
        fixture.Chain.SetBlockHash(100, "hash-100");
        await fixture.Run(AddressA, new HeadInfo(110, "hash-110"));

        var afterSecond = fixture.InvoiceFromGateway();
        Assert.Equal(2, afterSecond.Payments.Count);
        Assert.Equal(["100", "50"], afterSecond.Payments.Select(payment => payment.Data.Amount));

        fixture.Chain.SetBalance(AddressA, AssetId.Native, BigInteger.Zero);
        fixture.Chain.SetBlockHash(100, "hash-100");
        fixture.Chain.SetBlockHash(110, "hash-110");
        await fixture.Run(AddressA, new HeadInfo(111, "hash-111"));

        Assert.Equal(2, fixture.InvoiceFromGateway().Payments.Count);
        Assert.Equal(BigInteger.Zero, fixture.VaultAsset(AddressA).LastObservedBalance);
    }

    [Fact]
    public async Task NativeBalanceIncreaseUsesLocatedTransfersWithBalanceHistoryDiscovery()
    {
        var fixture = CreateFixture();
        fixture.Chain.Capabilities = new ChainCapabilities(
            new Probabilistic(1), NativeDepositDiscovery.BalanceHistory);
        await fixture.AddWatch(AddressA);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        fixture.Chain.SetBalance(AddressA, AssetId.Native, 100);
        fixture.Chain.SetResolvedTransfers(
            AddressA, AssetId.Native, new ResolvedTransfer(Tx1, 100));

        await fixture.ReconcileAt(
            new HeadInfo(100, "hash-100"),
            [new WatchWork(fixture.VaultAsset(AddressA), null)],
            Now,
            TestContext.Current.CancellationToken);

        var payment = Assert.Single(fixture.InvoiceFromGateway().Payments);
        Assert.Equal("100", payment.Data.Amount);
        Assert.Equal(Tx1, payment.Data.TxHash);
        Assert.Equal(1, fixture.Chain.OperationCounts["LocateIncomingTransfers"]);
        Assert.False(fixture.Chain.OperationCounts.ContainsKey("ResolveTransactionHash"));
    }

    [Fact]
    public async Task NativeBalanceIncreaseWithoutLocatedEvidenceIsCreditedAsResidual()
    {
        var fixture = CreateFixture();
        fixture.Chain.Capabilities = new ChainCapabilities(
            new Probabilistic(1), NativeDepositDiscovery.BalanceHistory);
        await fixture.AddWatch(AddressA);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        fixture.Chain.SetBalance(AddressA, AssetId.Native, 50);

        await fixture.ReconcileAt(
            new HeadInfo(100, "hash-100"),
            [new WatchWork(fixture.VaultAsset(AddressA), null)],
            Now,
            TestContext.Current.CancellationToken);

        var payment = Assert.Single(fixture.InvoiceFromGateway().Payments);
        Assert.Equal("50", payment.Data.Amount);
        Assert.Null(payment.Data.TxHash);
        Assert.Equal(1, fixture.Chain.OperationCounts["LocateIncomingTransfers"]);
    }

    [Fact]
    public async Task HashlessFreshDepositIsResolvedFromStartBlock()
    {
        var fixture = CreateFixture();
        await fixture.AddWatch(AddressA);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        var watch = fixture.VaultAsset(AddressA);
        watch.Vault.StartBlock = 90;
        await fixture.VaultAssets.Save(watch, TestContext.Current.CancellationToken);
        fixture.Chain.SetBalance(AddressA, AssetId.Native, 100);
        fixture.Chain.SetResolvedTransfers(
            AddressA, AssetId.Native, new ResolvedTransfer(Tx1, 100));

        await fixture.ReconcileAt(
            new HeadInfo(100, "hash-100"),
            [new WatchWork(watch, null)],
            Now,
            TestContext.Current.CancellationToken);

        var payment = Assert.Single(fixture.InvoiceFromGateway().Payments);
        Assert.Equal(90, payment.Data.LastBalanceBlock);
        Assert.Equal(Tx1, payment.Data.TxHash);
        Assert.True(payment.Data.TxLookupDone);
        Assert.Equal(1, fixture.Chain.OperationCounts["ResolveIncomingTransfers"]);
    }

    [Fact]
    public async Task NativeLocatorFailureLeavesBalanceUnchangedAndRetriesNextCycle()
    {
        var fixture = CreateFixture();
        fixture.Chain.Capabilities = new ChainCapabilities(
            new Probabilistic(1), NativeDepositDiscovery.BalanceHistory);
        await fixture.AddWatch(AddressA);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        fixture.Chain.SetBalance(AddressA, AssetId.Native, 50);
        fixture.Chain.Failure = operation => operation == "LocateIncomingTransfers"
            ? new ChainRpcException("temporary locator failure", transient: true)
            : null;

        await fixture.ReconcileAt(
            new HeadInfo(100, "hash-100"),
            [new WatchWork(fixture.VaultAsset(AddressA), null)],
            Now,
            TestContext.Current.CancellationToken);

        Assert.Empty(fixture.InvoiceFromGateway().Payments);
        Assert.Equal(BigInteger.Zero, fixture.VaultAsset(AddressA).LastObservedBalance);

        fixture.Chain.Failure = null;
        await fixture.ReconcileAt(
            new HeadInfo(100, "hash-100"),
            [new WatchWork(fixture.VaultAsset(AddressA), null)],
            Now,
            TestContext.Current.CancellationToken);

        Assert.Equal("50", Assert.Single(fixture.InvoiceFromGateway().Payments).Data.Amount);
        Assert.Equal(2, fixture.Chain.OperationCounts["LocateIncomingTransfers"]);
    }

    [Fact]
    public async Task FreshAllocationUsesZeroBaselineAndCreditsTheFirstBalance()
    {
        var fixture = CreateFixture();
        await fixture.AddWatch(AddressA);
        var watch = fixture.VaultAsset(AddressA);
        watch.LastObservedBalance = 100;
        await fixture.VaultAssets.Save(watch, TestContext.Current.CancellationToken);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        fixture.Chain.SetBalance(AddressA, AssetId.Native, 100);

        await fixture.Run(AddressA, new HeadInfo(100, "hash-100"));

        Assert.Equal("100", Assert.Single(fixture.InvoiceFromGateway().Payments).Data.Amount);
        Assert.Equal(new BigInteger(100), fixture.VaultAsset(AddressA).LastObservedBalance);
    }

    [Fact]
    public async Task MissingInvoiceSnapshotUpdatesBalanceWithoutChangingLifecycle()
    {
        var fixture = CreateFixture();
        await fixture.AddWatch(AddressA);
        fixture.Chain.SetBalance(AddressA, AssetId.Native, 100);

        await fixture.Run(AddressA, new HeadInfo(100, "hash-100"));

        var watch = fixture.VaultAsset(AddressA);
        Assert.Equal(new BigInteger(100), watch.LastObservedBalance);
        Assert.Equal(100, watch.BalanceBlock);
        Assert.Equal(VaultAssetTier.Active, watch.Tier);
        Assert.Null(watch.CloseReason);
        Assert.Equal(0, watch.PaymentCount);
    }

    [Fact]
    public async Task FirstDetectedTokenTransferIsCreditedBeforeAnyBalanceBaselineExists()
    {
        var token = AssetId.FungibleToken("0x3333333333333333333333333333333333333333", EvmAddressCodec.Instance);
        var descriptor = new AssetDescriptor(
            BuiltInChains.Ethereum.Key, token, "TKN", "Test Token", "TKN", "TKN-ETH", 0, 0, null);
        var fixture = CreateFixture(descriptor);
        await fixture.AddWatch(AddressA, asset: token);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        fixture.Chain.SetBalance(AddressA, token, 100);
        fixture.Chain.SetTransactionHashes(AddressA, token, Tx1);
        var watch = fixture.VaultAsset(AddressA);
        watch.Vault.StartBlock = 99;
        await fixture.VaultAssets.Save(watch, TestContext.Current.CancellationToken);

        await fixture.ReconcileAt(
            new HeadInfo(100, "hash-100"),
            [new WatchWork(watch, null)],
            Now,
            TestContext.Current.CancellationToken);

        var payment = Assert.Single(fixture.InvoiceFromGateway().Payments);
        Assert.Equal("100", payment.Data.Amount);
        Assert.Equal(token.Key, payment.Data.Asset);
        Assert.Equal(new BigInteger(100), fixture.VaultAsset(AddressA).LastObservedBalance);
    }

    [Fact]
    public async Task NewTokenDepositIsCreditedWithoutCreditingThePreexistingBalance()
    {
        var token = AssetId.FungibleToken("0x3333333333333333333333333333333333333333", EvmAddressCodec.Instance);
        var descriptor = new AssetDescriptor(
            BuiltInChains.Ethereum.Key, token, "TKN", "Test Token", "TKN", "TKN-ETH", 0, 0, null);
        var fixture = CreateFixture(descriptor);
        await fixture.AddWatch(AddressA, asset: token);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        fixture.Chain.SetBalance(AddressA, token, 250);
        var transfer = new IncomingTransfer(8, AddressA, token, Tx2, 0, 250);
        fixture.Chain.SetTransactionHashes(AddressA, token, Tx2);
        var watch = fixture.VaultAsset(AddressA);
        watch.Vault.StartBlock = 7;
        await fixture.VaultAssets.Save(watch, TestContext.Current.CancellationToken);

        await fixture.ReconcileAt(
            new HeadInfo(8, "hash-8"),
            [new WatchWork(watch, null, IncomingTransfers: [transfer])],
            Now,
            TestContext.Current.CancellationToken);

        var payment = Assert.Single(fixture.InvoiceFromGateway().Payments);
        Assert.Equal("250", payment.Data.Amount);
        Assert.Equal(Tx2, payment.Data.TxHash);
        Assert.Equal(7, payment.Data.LastBalanceBlock);
        Assert.Equal(new BigInteger(250), fixture.VaultAsset(AddressA).LastObservedBalance);
    }

    [Fact]
    public async Task PrefundingBeforeAllocationIsExcludedAndLaterTokenDepositIsCreditedInFull()
    {
        var token = AssetId.FungibleToken("0x3333333333333333333333333333333333333333", EvmAddressCodec.Instance);
        var descriptor = new AssetDescriptor(
            BuiltInChains.Ethereum.Key, token, "TKN", "Test Token", "TKN", "TKN-ETH", 0, 0, null);
        var fixture = CreateFixture(descriptor);
        await fixture.AddWatch(AddressA, asset: token);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        var watch = fixture.VaultAsset(AddressA);
        watch.Vault.StartBlock = 10;
        await fixture.VaultAssets.Save(watch, TestContext.Current.CancellationToken);

        fixture.Chain.SetBalance(AddressA, token, 100);
        await fixture.ReconcileAt(
            new HeadInfo(10, "hash-10"),
            [new WatchWork(fixture.VaultAsset(AddressA), null)],
            Now, TestContext.Current.CancellationToken);

        Assert.Equal("100", Assert.Single(fixture.InvoiceFromGateway().Payments).Data.Amount);
        Assert.Equal(new BigInteger(100), fixture.VaultAsset(AddressA).LastObservedBalance);

        var transfer = new IncomingTransfer(11, AddressA, token, Tx1, 0, 50);
        fixture.Chain.SetBalance(AddressA, token, 150);
        await fixture.ReconcileAt(
            new HeadInfo(11, "hash-11"),
            [new WatchWork(fixture.VaultAsset(AddressA), null,
                IncomingTransfers: [transfer])],
            Now, TestContext.Current.CancellationToken);

        var payment = fixture.InvoiceFromGateway().Payments.OrderBy(payment => payment.Data.Ordinal).Last();
        Assert.Equal("50", payment.Data.Amount);
        Assert.Equal(Tx1, payment.Data.TxHash);
        Assert.Equal(new BigInteger(150), fixture.VaultAsset(AddressA).LastObservedBalance);
    }

    [Fact]
    public async Task MatchingTransfersAreCreditedSeparatelyAndMismatchedTransfersRemainInformational()
    {
        var token = AssetId.FungibleToken("0x3333333333333333333333333333333333333333", EvmAddressCodec.Instance);
        var descriptor = new AssetDescriptor(
            BuiltInChains.Ethereum.Key, token, "TKN", "Test Token", "TKN", "TKN-ETH", 0, 0, null);
        var fixture = CreateFixture(descriptor);
        await fixture.AddWatch(AddressA, asset: token);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        var watch = fixture.VaultAsset(AddressA);
        watch.Vault.StartBlock = 10;
        await fixture.VaultAssets.Save(watch, TestContext.Current.CancellationToken);
        fixture.Chain.SetBalance(AddressA, token, 100);
        var transfers = new[]
        {
            new IncomingTransfer(11, AddressA, token, Tx1, 0, 40),
            new IncomingTransfer(11, AddressA, token, Tx2, 1, 60)
        };
        await fixture.ReconcileAt(
            new HeadInfo(11, "hash-11"),
            [new WatchWork(watch, null, IncomingTransfers: transfers)],
            Now, TestContext.Current.CancellationToken);

        var payments = fixture.InvoiceFromGateway().Payments.OrderBy(payment => payment.Data.Ordinal).ToList();
        Assert.Equal(["40", "60"], payments.Select(payment => payment.Data.Amount));
        Assert.Equal([Tx1, Tx2], payments.Select(payment => payment.Data.TxHash));
        Assert.Equal([
                PaymentIds.Create(token, BuiltInChains.Ethereum.NetworkId, AddressA, 0),
                PaymentIds.Create(token, BuiltInChains.Ethereum.NetworkId, AddressA, 1)
            ],
            payments.Select(payment => payment.Id));
        Assert.Equal([new BigInteger(40), new BigInteger(100)],
            payments.Select(payment => payment.Data.BalanceAfterUnits));
        Assert.All(payments, payment => Assert.NotNull(payment.Data.TxHash));

        var aggregate = CreateFixture(descriptor);
        await aggregate.AddWatch(AddressB, asset: token);
        aggregate.Invoices.AddInvoice(aggregate.Invoice());
        var aggregateWatch = aggregate.VaultAsset(AddressB);
        aggregateWatch.Vault.StartBlock = 10;
        await aggregate.VaultAssets.Save(aggregateWatch, TestContext.Current.CancellationToken);
        aggregate.Chain.SetBalance(AddressB, token, 100);
        var mismatchedTransfers = new[]
        {
            new IncomingTransfer(11, AddressB, token, Tx1, 0, 40),
            new IncomingTransfer(11, AddressB, token, Tx2, 1, 30)
        };
        await aggregate.ReconcileAt(
            new HeadInfo(11, "hash-11"),
            [new WatchWork(aggregateWatch, null,
                IncomingTransfers: mismatchedTransfers)],
            Now, TestContext.Current.CancellationToken);

        var aggregatePayments = aggregate.InvoiceFromGateway().Payments
            .OrderBy(payment => payment.Data.Ordinal).ToArray();
        Assert.Equal(["40", "30", "30"], aggregate.InvoiceFromGateway().Payments
            .OrderBy(payment => payment.Data.Ordinal)
            .Select(payment => payment.Data.Amount));
        Assert.Equal([Tx1, Tx2, null], aggregatePayments.Select(payment => payment.Data.TxHash));
        Assert.Contains(aggregate.Logs.Entries,
            message => message.Contains("Unattributed residual", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TransfersAcrossSkippedBlocksAreBothCredited()
    {
        var token = AssetId.FungibleToken("0x3333333333333333333333333333333333333333", EvmAddressCodec.Instance);
        var descriptor = new AssetDescriptor(
            BuiltInChains.Ethereum.Key, token, "TKN", "Test Token", "TKN", "TKN-ETH", 0, 0, null);
        var fixture = CreateFixture(descriptor);
        await fixture.AddWatch(AddressA, asset: token);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        var watch = fixture.VaultAsset(AddressA);
        watch.Vault.StartBlock = 10;
        await fixture.VaultAssets.Save(watch, TestContext.Current.CancellationToken);
        fixture.Chain.SetBalance(AddressA, token, 40);
        await fixture.ReconcileAt(
            new HeadInfo(12, "hash-12"),
            [new WatchWork(fixture.VaultAsset(AddressA), null,
                IncomingTransfers: [new IncomingTransfer(12, AddressA, token, Tx1, 0, 40)])],
            Now, TestContext.Current.CancellationToken);

        fixture.Chain.SetBalance(AddressA, token, 100);
        await fixture.ReconcileAt(
            new HeadInfo(15, "hash-15"),
            [new WatchWork(fixture.VaultAsset(AddressA), null,
                IncomingTransfers: [new IncomingTransfer(15, AddressA, token, Tx2, 0, 60)])],
            Now, TestContext.Current.CancellationToken);

        Assert.Equal(["40", "60"], fixture.InvoiceFromGateway().Payments
            .OrderBy(payment => payment.Data.Ordinal)
            .Select(payment => payment.Data.Amount));
    }

    [Fact]
    public async Task NativeBalanceDeltaSplitsWhenTransactionsSumToTheDelta()
    {
        var fixture = CreateFixture();
        await fixture.AddWatch(AddressA);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        var watch = fixture.VaultAsset(AddressA);
        watch.Vault.StartBlock = 10;
        await fixture.VaultAssets.Save(watch, TestContext.Current.CancellationToken);
        watch.LastObservedBalance = 100;
        watch.BalanceBlock = 10;
        fixture.Chain.SetBalance(AddressA, AssetId.Native, 200);

        await fixture.ReconcileAt(
            new HeadInfo(11, "hash-11"),
            [new WatchWork(watch, null, IncomingTransfers:
            [
                new IncomingTransfer(11, AddressA, AssetId.Native, Tx1, 0, 40),
                new IncomingTransfer(11, AddressA, AssetId.Native, Tx2, 1, 60)
            ])],
            Now, TestContext.Current.CancellationToken);

        Assert.Equal(["40", "60"], fixture.InvoiceFromGateway().Payments
            .OrderBy(payment => payment.Data.Ordinal)
            .Select(payment => payment.Data.Amount));
    }

    [Fact]
    public async Task CatchUpUsesTipBalancesWithoutArchiveState()
    {
        var token = AssetId.FungibleToken("0x3333333333333333333333333333333333333333", EvmAddressCodec.Instance);
        var descriptor = new AssetDescriptor(
            BuiltInChains.Ethereum.Key, token, "TKN", "Test Token", "TKN", "TKN-ETH", 0, 0, null);
        var fixture = CreateFixture(descriptor);
        await fixture.AddWatch(AddressA, asset: token);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        var watch = fixture.VaultAsset(AddressA);
        watch.Vault.StartBlock = 10;
        await fixture.VaultAssets.Save(watch, TestContext.Current.CancellationToken);
        fixture.Chain.NonArchiveMode = true;
        fixture.Chain.SetBalance(AddressA, token, BigInteger.Zero);
        await fixture.ReconcileAt(
            new HeadInfo(10, "hash-10"),
            [new WatchWork(fixture.VaultAsset(AddressA), null)],
            Now, TestContext.Current.CancellationToken);

        fixture.Chain.SetBalance(AddressA, token, 150);
        var transfer = new IncomingTransfer(12, AddressA, token, Tx1, 0, 150);
        await fixture.ReconcileAt(
            new HeadInfo(12, "hash-12"),
            [new WatchWork(fixture.VaultAsset(AddressA), null,
                IncomingTransfers: [transfer])],
            Now, TestContext.Current.CancellationToken);

        var payment = Assert.Single(fixture.InvoiceFromGateway().Payments);
        Assert.Equal("150", payment.Data.Amount);
        await Assert.ThrowsAsync<ChainRpcException>(() =>
            fixture.Chain.ReadBalanceAtBlock(AddressA, token, 11, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RandomizedTipOnlyDepositsNeverOverCreditOrDoubleCredit()
    {
        var token = AssetId.FungibleToken("0x3333333333333333333333333333333333333333", EvmAddressCodec.Instance);
        var descriptor = new AssetDescriptor(
            BuiltInChains.Ethereum.Key, token, "TKN", "Test Token", "TKN", "TKN-ETH", 0, 0, null);

        for (var seed = 0; seed < 8; seed++)
        {
            var fixture = CreateFixture(descriptor);
            await fixture.AddWatch(AddressA, asset: token);
            fixture.Invoices.AddInvoice(fixture.Invoice());
            fixture.Chain.NonArchiveMode = true;
            var random = new Random(seed);
            var balance = BigInteger.Zero;
            var totalReceived = BigInteger.Zero;
            for (var block = 1; block <= 70; block++)
            {
                var choice = random.Next(10);
                if (choice == 0)
                {
                    fixture.Chain.AddSweep(AddressA, token, balance);
                    balance = 0;
                }
                else if (choice < 5)
                {
                    var deposit = new BigInteger(random.Next(1, 101));
                    balance += deposit;
                    totalReceived += deposit;
                    fixture.Chain.AddIncoming(new IncomingTransfer(
                        block, AddressA, token, $"tx-{seed}-{block}", 0, deposit));
                }

                fixture.Chain.SetBalance(AddressA, token, balance);
                var transfers = await fixture.Chain.ScanIncoming(
                    block, block, new WatchedSet([new WatchedAsset(AddressA, token)]),
                    TestContext.Current.CancellationToken);
                await fixture.ReconcileAt(
                    new HeadInfo(block, $"hash-{block}"),
                    [new WatchWork(fixture.VaultAsset(AddressA), null, IncomingTransfers: transfers)],
                    Now, TestContext.Current.CancellationToken);
            }

            var payments = fixture.InvoiceFromGateway().Payments;
            var credited = payments.Aggregate(BigInteger.Zero, (sum, payment) => sum + payment.Data.AmountUnits);
            Assert.Equal(totalReceived, credited);
            Assert.Equal(balance, fixture.VaultAsset(AddressA).LastObservedBalance);
            await Assert.ThrowsAsync<ChainRpcException>(() =>
                fixture.Chain.ReadBalanceAtBlock(AddressA, token, 1, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task MissingTokenCatalogEntryIsNotReadOrClosedByReconciliation()
    {
        var fixture = CreateFixture();
        var token = AssetId.FungibleToken("0x3333333333333333333333333333333333333333", EvmAddressCodec.Instance);
        await fixture.VaultAssets.EnsureVaultAssets(
            "store", "invoice", BuiltInChains.Ethereum.Key, AddressA, [token],
            Now.AddDays(1), null, TestContext.Current.CancellationToken);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        fixture.Chain.SetBalance(AddressA, token, BigInteger.Pow(10, 30));

        await fixture.Run(AddressA, new HeadInfo(100, "hash-100"));

        var watch = fixture.VaultAsset(AddressA);
        Assert.Equal(BigInteger.Zero, watch.LastObservedBalance);
        Assert.Equal(VaultAssetTier.Active, watch.Tier);
        Assert.Null(watch.CloseReason);
        Assert.DoesNotContain("ObserveBalances", fixture.Chain.OperationCounts.Keys);
        Assert.Empty(fixture.InvoiceFromGateway().Payments);
    }

    [Fact]
    public async Task DepositAfterInvoiceClosureRemainsTracked()
    {
        var fixture = CreateFixture();
        await fixture.AddWatch(AddressA);
        var watch = fixture.VaultAsset(AddressA);
        watch.LastObservedBalance = 100;
        watch.BalanceBlock = 99;
        watch.PaymentCount = 1;
        watch.Tier = VaultAssetTier.Dormant;
        watch.ClosedAt = Now.AddHours(-1);
        watch.CloseReason = CloseReason.Settled;
        await fixture.VaultAssets.Save(watch, TestContext.Current.CancellationToken);

        var existingPayment = new VaultPaymentData
        {
            Address = AddressA,
            Asset = AssetId.NativeKey,
            Amount = "100",
            PreviousBalance = "0",
            BalanceAfter = "100",
            Ordinal = 0,
            LastBalanceBlock = 98,
            SeenBlock = 99,
            SeenBlockHash = "hash-99",
            TxHash = Tx1,
            TxLookupDone = true
        };
        fixture.Invoices.AddInvoice(fixture.Invoice() with
        {
            Status = InvoiceStatus.Settled,
            Payments = [new PaymentView("payment-0", PaymentStatus.Settled, existingPayment)]
        });
        fixture.Chain.SetBlockHash(99, "hash-99");
        fixture.Chain.SetBalance(AddressA, AssetId.Native, 150);
        fixture.Chain.SetTransactionHashes(AddressA, AssetId.Native, Tx2);

        await fixture.Run(AddressA, new HeadInfo(100, "hash-100"));

        Assert.Equal(new BigInteger(150), fixture.VaultAsset(AddressA).LastObservedBalance);
        Assert.Equal(2, fixture.VaultAsset(AddressA).PaymentCount);
        Assert.Equal(["100", "50"], fixture.InvoiceFromGateway().Payments.Select(payment => payment.Data.Amount));
    }

    [Fact]
    public async Task CrashAfterAddingPaymentBeforeSavingWatchDoesNotDoubleCreditOnRestart()
    {
        var fixture = CreateFixture();
        await fixture.AddWatch(AddressA);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        await fixture.Run(AddressA, new HeadInfo(99, "hash-99"));
        fixture.Chain.SetBalance(AddressA, AssetId.Native, 100);
        fixture.Chain.SetTransactionHashes(AddressA, AssetId.Native, Tx1);
        var failOnce = true;
        fixture.VaultAssets.SaveFailure = _ =>
        {
            if (!failOnce)
                return null;
            failOnce = false;
            return new IOException("simulated crash before watch persistence");
        };

        await Assert.ThrowsAsync<IOException>(() => fixture.Run(AddressA, new HeadInfo(100, "hash-100")));
        Assert.Single(fixture.InvoiceFromGateway().Payments);
        Assert.Equal(BigInteger.Zero, fixture.VaultAsset(AddressA).LastObservedBalance);

        fixture.VaultAssets.SaveFailure = null;
        await fixture.Run(AddressA, new HeadInfo(100, "hash-100"));

        Assert.Single(fixture.InvoiceFromGateway().Payments);
        Assert.Equal(new BigInteger(100), fixture.VaultAsset(AddressA).LastObservedBalance);
        Assert.Equal(1, fixture.VaultAsset(AddressA).PaymentCount);
    }

    [Fact]
    public async Task ReorgKeepsCoveredPaymentAndInvalidatesPaymentNoLongerCovered()
    {
        var kept = CreateFixture();
        await kept.AddWatch(AddressA);
        kept.Invoices.AddInvoice(kept.Invoice());
        await kept.Run(AddressA, new HeadInfo(99, "hash-99"));
        kept.Chain.SetBalance(AddressA, AssetId.Native, 100);
        kept.Chain.SetTransactionHashes(AddressA, AssetId.Native, Tx1);
        kept.Chain.SetBlockHash(100, "hash-100");
        await kept.Run(AddressA, new HeadInfo(100, "hash-100"));
        Assert.Equal(100, kept.InvoiceFromGateway().Payments[0].Data.SeenBlock);
        Assert.Equal("hash-100", kept.InvoiceFromGateway().Payments[0].Data.SeenBlockHash);
        kept.Chain.SetBlockHash(100, "orphaned-hash");
        var hashReadsBeforeReorg = kept.Chain.OperationCounts.GetValueOrDefault("GetBlockHashes");
        await kept.ReconcileAt(
            new HeadInfo(120, "hash-120"),
            [new WatchWork(kept.VaultAsset(AddressA), null)],
            Now, TestContext.Current.CancellationToken);
        var reorgHashRequests = kept.Chain.BlockHashRequests.Skip(hashReadsBeforeReorg).ToArray();
        Assert.Contains(reorgHashRequests, request => request.SequenceEqual([100L]));
        Assert.Contains(kept.Chain.ObservedPositions, position => position == 120);
        Assert.Contains(kept.Chain.BlockHashResponses,
            response => response.TryGetValue(100, out var hash) && hash == "orphaned-hash");
        Assert.Equal("orphaned-hash", (await kept.Chain.GetBlockHashes(
            [100], TestContext.Current.CancellationToken))[100]);
        Assert.True(kept.Chain.OperationCounts.GetValueOrDefault("GetBlockHashes") > hashReadsBeforeReorg);
        Assert.Equal(PaymentStatus.Processing, kept.InvoiceFromGateway().Payments[0].Status);
        Assert.Equal(120, kept.InvoiceFromGateway().Payments[0].Data.SeenBlock);
        Assert.Contains(kept.Logs.Entries, message => message.Contains("Reorg detected", StringComparison.Ordinal));

        var invalidated = CreateFixture();
        await invalidated.AddWatch(AddressA);
        invalidated.Invoices.AddInvoice(invalidated.Invoice());
        await invalidated.Run(AddressA, new HeadInfo(99, "hash-99"));
        invalidated.Chain.SetBalance(AddressA, AssetId.Native, 100);
        invalidated.Chain.SetTransactionHashes(AddressA, AssetId.Native, Tx1);
        invalidated.Chain.SetBlockHash(100, "hash-100");
        await invalidated.Run(AddressA, new HeadInfo(100, "hash-100"));
        invalidated.Chain.SetBalance(AddressA, AssetId.Native, 0);
        invalidated.Chain.SetBlockHash(100, "orphaned-hash");
        await invalidated.ReconcileAt(
            new HeadInfo(120, "hash-120"),
            [new WatchWork(invalidated.VaultAsset(AddressA), null)],
            Now, TestContext.Current.CancellationToken);
        Assert.Equal(PaymentStatus.Unaccounted, invalidated.InvoiceFromGateway().Payments[0].Status);
        Assert.Equal(BigInteger.Zero, invalidated.VaultAsset(AddressA).LastObservedBalance);
    }

    [Fact]
    public async Task ReorgBelowStoredBalanceBlockInvalidatesOrphanWithoutFetchingFutureHash()
    {
        var fixture = CreateFixture();
        await fixture.AddWatch(AddressA);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        fixture.Chain.SetBalance(AddressA, AssetId.Native, 100);
        fixture.Chain.SetTransactionHashes(AddressA, AssetId.Native, Tx1);
        await fixture.Run(AddressA, new HeadInfo(15, "hash-15"));

        fixture.Chain.SetBalance(AddressA, AssetId.Native, BigInteger.Zero);
        var hashRequestsBeforeReorg = fixture.Chain.BlockHashRequests.Count;
        await fixture.Run(AddressA, new HeadInfo(3, "hash-3"));

        var payment = Assert.Single(fixture.InvoiceFromGateway().Payments);
        Assert.Equal(PaymentStatus.Unaccounted, payment.Status);
        Assert.Equal(BigInteger.Zero, fixture.VaultAsset(AddressA).LastObservedBalance);
        Assert.Equal(3, fixture.VaultAsset(AddressA).BalanceBlock);
        Assert.DoesNotContain(
            fixture.Chain.BlockHashRequests.Skip(hashRequestsBeforeReorg),
            request => request.Any(number => number > 3));
        Assert.DoesNotContain(fixture.Logs.Entries,
            message => message.Contains("Could not prefetch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ObservationBeforePaymentLookupRangeDefersWithoutInvalidatingOrCreditingResidual()
    {
        var fixture = CreateFixture();
        await fixture.AddWatch(AddressA);
        fixture.Invoices.AddInvoice(fixture.Invoice() with
        {
            Payments =
            [
                new PaymentView(
                    "existing-payment",
                    PaymentStatus.Processing,
                    new VaultPaymentData
                    {
                        Address = AddressA,
                        Asset = AssetId.NativeKey,
                        Amount = "100",
                        PreviousBalance = "0",
                        BalanceAfter = "100",
                        LastBalanceBlock = 90,
                        SeenBlock = 100,
                        SeenBlockHash = "hash-100",
                        TxHash = Tx1,
                        TxLookupDone = true
                    })
            ]
        });
        var watch = fixture.VaultAsset(AddressA);
        watch.LastObservedBalance = 100;
        watch.PaymentCount = 1;
        await fixture.VaultAssets.Save(watch, TestContext.Current.CancellationToken);
        fixture.Chain.SetBalance(AddressA, AssetId.Native, BigInteger.Zero);

        await fixture.ReconcileAt(
            new HeadInfo(50, "hash-50"),
            [new WatchWork(watch, null)],
            Now,
            TestContext.Current.CancellationToken);

        var payment = Assert.Single(fixture.InvoiceFromGateway().Payments);
        Assert.Equal(PaymentStatus.Processing, payment.Status);
        Assert.Equal(new BigInteger(100), fixture.VaultAsset(AddressA).LastObservedBalance);
        Assert.Equal(1, fixture.VaultAsset(AddressA).PaymentCount);
        Assert.Contains(fixture.Logs.Entries,
            message => message.Contains("Deferring reconciliation", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Logs.Entries,
            message => message.Contains("Unattributed residual", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DivergentBalanceObservationPositionsAbortBeforeCrediting()
    {
        var fixture = CreateFixture();
        await fixture.AddWatch(AddressA);
        await fixture.AddWatch(AddressB);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        fixture.Chain.SetBalance(AddressA, AssetId.Native, 100);
        fixture.Chain.SetBalance(AddressB, AssetId.Native, 200);
        fixture.Chain.ObservationPosition = (request, _) =>
            request.Address == AddressA ? 50 : 50 + 33;
        var watches = await fixture.VaultAssets.GetVaultAssets(
            "store", "invoice", BuiltInChains.Ethereum.Key, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ChainRpcException>(() => fixture.ReconcileAt(
            new HeadInfo(50, "hash-50"),
            watches.Select(watch => new WatchWork(watch, null)).ToArray(),
            Now,
            TestContext.Current.CancellationToken));

        Assert.Empty(fixture.InvoiceFromGateway().Payments);
        Assert.All(watches, watch =>
            Assert.Equal(BigInteger.Zero, fixture.VaultAsset(watch.Address).LastObservedBalance));
        Assert.Contains(fixture.Logs.Entries,
            message => message.Contains("observation positions are inconsistent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ObservationFarAheadOfInitialHeadRefreshesHeadBeforeReconciling()
    {
        var fixture = CreateFixture();
        await fixture.AddWatch(AddressA);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        fixture.Chain.SetBalance(AddressA, AssetId.Native, 100);
        fixture.Chain.ObservationPosition = (_, _) =>
        {
            fixture.Chain.Head = 1000;
            fixture.Chain.HeadHash = "hash-1000";
            return 1000;
        };
        var watch = fixture.VaultAsset(AddressA);

        await fixture.ReconcileAt(
            new HeadInfo(50, "hash-50"),
            [new WatchWork(watch, null)],
            Now,
            TestContext.Current.CancellationToken);

        var payment = Assert.Single(fixture.InvoiceFromGateway().Payments);
        Assert.Equal(1000, payment.Data.SeenBlock);
        Assert.Equal(new BigInteger(100), fixture.VaultAsset(AddressA).LastObservedBalance);
        Assert.Contains(fixture.Logs.Entries,
            message => message.Contains("Refreshed chain head", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RegressingGroupObservationThrowsBeforeApplyingBalance()
    {
        var fixture = CreateFixture();
        await fixture.AddWatch(AddressA);
        var watch = fixture.VaultAsset(AddressA);
        watch.LastObservedBalance = 100;
        watch.BalanceBlock = 15;
        await fixture.VaultAssets.Save(watch, TestContext.Current.CancellationToken);
        fixture.Chain.SetBalance(AddressA, AssetId.Native, 50);
        fixture.Chain.ObservationPosition = (_, _) => 3;

        await Assert.ThrowsAsync<ChainRpcException>(() => fixture.ReconcileAt(
            new HeadInfo(20, "head-20"),
            [new WatchWork(watch, null)],
            Now,
            TestContext.Current.CancellationToken,
            minimumPosition: 15));

        var unchanged = fixture.VaultAsset(AddressA);
        Assert.Equal(100, unchanged.LastObservedBalance);
        Assert.Equal(15, unchanged.BalanceBlock);
    }

    [Fact]
    public async Task UnresolvedHashDoesNotBlockCreditButUnrepresentableAmountIsNotCredited()
    {
        var unresolved = CreateFixture();
        await unresolved.AddWatch(AddressA);
        unresolved.Invoices.AddInvoice(unresolved.Invoice());
        await unresolved.Run(AddressA, new HeadInfo(99, "hash-99"));
        unresolved.Chain.SetBalance(AddressA, AssetId.Native, 100);
        await unresolved.Run(AddressA, new HeadInfo(100, "hash-100"));
        Assert.Single(unresolved.InvoiceFromGateway().Payments);
        Assert.Null(unresolved.InvoiceFromGateway().Payments[0].Data.TxHash);
        Assert.Equal(new BigInteger(100), unresolved.VaultAsset(AddressA).LastObservedBalance);

        var tooLarge = CreateFixture();
        await tooLarge.AddWatch(AddressA);
        tooLarge.Invoices.AddInvoice(tooLarge.Invoice());
        await tooLarge.Run(AddressA, new HeadInfo(99, "hash-99"));
        tooLarge.Chain.SetBalance(AddressA, AssetId.Native, new BigInteger(decimal.MaxValue) + 1);
        tooLarge.Chain.SetTransactionHashes(AddressA, AssetId.Native, Tx1);
        await tooLarge.Run(AddressA, new HeadInfo(100, "hash-100"));
        Assert.Empty(tooLarge.InvoiceFromGateway().Payments);
        Assert.Equal(new BigInteger(decimal.MaxValue) + 1, tooLarge.VaultAsset(AddressA).LastObservedBalance);
    }

    [Fact]
    public async Task TransactionHashLookupRpcFailureDoesNotMarkLookupComplete()
    {
        var fixture = CreateFixture();
        await fixture.AddWatch(AddressA);
        fixture.Invoices.AddInvoice(fixture.Invoice() with
        {
            Payments =
            [
                new PaymentView(
                    "existing-payment",
                    PaymentStatus.Processing,
                    new VaultPaymentData
                    {
                        Address = AddressA,
                        Asset = AssetId.NativeKey,
                        Amount = "100",
                        PreviousBalance = "0",
                        BalanceAfter = "100",
                        SeenBlock = 100,
                        SeenBlockHash = "hash-100"
                    })
            ]
        });
        fixture.Chain.Failure = operation => operation == "ResolveIncomingTransfers"
            ? new ChainRpcException("temporary lookup failure", transient: true)
            : null;

        await fixture.Run(AddressA, new HeadInfo(110, "hash-110"));

        var payment = Assert.Single(fixture.InvoiceFromGateway().Payments);
        Assert.False(payment.Data.TxLookupDone);
        Assert.Null(payment.Data.TxHash);
        Assert.Equal(PaymentStatus.Processing, payment.Status);
    }

    [Fact]
    public async Task SettlementOccursAtExactConfirmationThreshold()
    {
        var fixture = CreateFixture();
        await fixture.AddWatch(AddressA);
        fixture.Invoices.AddInvoice(fixture.Invoice(requiredConfirmations: 14));
        await fixture.Run(AddressA, new HeadInfo(99, "hash-99"));
        fixture.Chain.SetBalance(AddressA, AssetId.Native, 100);
        fixture.Chain.SetTransactionHashes(AddressA, AssetId.Native, Tx1);
        fixture.Chain.SetBlockHash(100, "hash-100");
        await fixture.Run(AddressA, new HeadInfo(100, "hash-100"));

        await fixture.ReconcileAt(
            new HeadInfo(113, "hash-113"),
            [new WatchWork(fixture.VaultAsset(AddressA), null)],
            Now, TestContext.Current.CancellationToken);
        Assert.Equal(PaymentStatus.Processing, fixture.InvoiceFromGateway().Payments[0].Status);

        await fixture.ReconcileAt(
            new HeadInfo(114, "hash-114"),
            [new WatchWork(fixture.VaultAsset(AddressA), null)],
            Now, TestContext.Current.CancellationToken);
        Assert.Equal(PaymentStatus.Settled, fixture.InvoiceFromGateway().Payments[0].Status);
    }

    [Fact]
    public async Task FailedBalanceReadLeavesWatchUntouchedAndOtherWatchesContinue()
    {
        var fixture = CreateFixture();
        await fixture.AddWatch(AddressA);
        await fixture.AddWatch(AddressB);
        fixture.Invoices.AddInvoice(fixture.Invoice());
        await fixture.Run(AddressB, new HeadInfo(99, "hash-99"));
        fixture.Chain.SetBalanceReadFailure(AddressA, AssetId.Native);
        fixture.Chain.SetBalance(AddressB, AssetId.Native, 20);
        fixture.Chain.SetTransactionHashes(AddressB, AssetId.Native, Tx2);

        await fixture.Run([AddressA, AddressB], new HeadInfo(100, "hash-100"));

        Assert.Equal(2, fixture.VaultAssets.SaveCalls);
        Assert.DoesNotContain(fixture.InvoiceFromGateway().Payments,
            payment => payment.Data.Address == AddressA);
        Assert.Single(fixture.InvoiceFromGateway().Payments,
            payment => payment.Data.Address == AddressB);
        Assert.Equal(BigInteger.Zero, fixture.VaultAsset(AddressA).LastObservedBalance);
        var warning = Assert.Single(fixture.Logs.Entries, entry => entry.Contains("Balance read failed"));
        Assert.Contains("store", warning);
        Assert.Contains(BuiltInChains.Ethereum.Key.Value, warning);
        Assert.Contains(AddressA, warning);
        Assert.Contains(AssetId.Native.Key, warning);
        Assert.Contains("method eth_call", warning);
        Assert.Contains("error data 0x", warning);
    }

    private static Fixture CreateFixture(AssetDescriptor? additionalAsset = null) => new(additionalAsset);

    private sealed class Fixture
    {
        public Fixture(AssetDescriptor? additionalAsset = null)
        {
            Chain = new ChainSimulator();
            VaultAssets = new InMemoryVaultAssetStore();
            Invoices = new FakeInvoiceGateway();
            Logs = new LogCapture();
            var loggerFactory = LoggerFactory.Create(builder =>
                builder.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
            var chain = BuiltInChains.Ethereum;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BTCPAY_MCPAY_ETHEREUM_FACTORY"] =
                    "0x2222222222222222222222222222222222222222",
                ["BTCPAY_MCPAY_ETHEREUM_INIT_CODE_HASH"] =
                    "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            }).Build();
            var chainOptions = new ChainOptionsRegistry([ChainOptions.From(configuration, chain)]);
            var families = new ChainFamilyRegistry([new SimulatedEvmFamily(Chain)]);
            var descriptor = new AssetDescriptor(
                chain.Key, AssetId.Native, chain.Native.Code, chain.Native.Name, chain.Native.Symbol,
                chain.PaymentMethodIdFor(chain.Native.Code), chain.Native.InvoiceDivisibility,
                chain.Native.Decimals, chain.Native.LogoDataUri);
            Reconciler = new BalanceReconciler(
                VaultAssets, Invoices,
                ChainRegistry.From(new ConfigurationBuilder().Build()), families, chainOptions,
                new SingleAssetCatalog(descriptor, additionalAsset), new ChainWatchStatus(),
                loggerFactory.CreateLogger<BalanceReconciler>());
        }

        public ChainSimulator Chain { get; }
        public InMemoryVaultAssetStore VaultAssets { get; }
        public FakeInvoiceGateway Invoices { get; }
        public LogCapture Logs { get; }
        public BalanceReconciler Reconciler { get; }

        public Task AddWatch(
            string address,
            DateTimeOffset? nextLifecycleCheckAt = null,
            AssetId? asset = null) =>
            VaultAssets.EnsureVaultAssets(
                "store", "invoice", BuiltInChains.Ethereum.Key, address, [asset ?? AssetId.Native],
                Now.AddDays(1), nextLifecycleCheckAt,
                TestContext.Current.CancellationToken);

        public InvoiceSnapshot Invoice(int requiredConfirmations = 14) =>
            new("invoice", "store", InvoiceStatus.Processing, Now.AddDays(1), Now.AddDays(8),
                default, [], Now)
            {
                RequiredConfirmations = requiredConfirmations
            };

        public InvoiceSnapshot InvoiceFromGateway() =>
            Invoices.Load(["invoice"], TestContext.Current.CancellationToken).GetAwaiter().GetResult()["invoice"];

        public VaultAsset VaultAsset(string address) =>
            VaultAssets.GetVaultAssets("store", "invoice", BuiltInChains.Ethereum.Key)
                .GetAwaiter().GetResult().Single(watch => watch.Address == address);

        public Task Run(string address, HeadInfo head) => Run([address], head);

        public async Task Run(IReadOnlyCollection<string> addresses, HeadInfo head)
        {
            var watches = await VaultAssets.GetVaultAssets(
                "store", "invoice", BuiltInChains.Ethereum.Key, TestContext.Current.CancellationToken);
            await ReconcileAt(
                head,
                watches.Where(watch => addresses.Contains(watch.Address))
                    .Select(watch => new WatchWork(watch, null)).ToList(),
                Now,
                TestContext.Current.CancellationToken);
        }

        public async Task ReconcileAt(
            HeadInfo head,
            IReadOnlyList<WatchWork> work,
            DateTimeOffset now,
            CancellationToken ct,
            long? minimumPosition = null)
        {
            Chain.Head = head.Number;
            Chain.HeadHash = head.Hash;
            Chain.SetBlockHash(head.Number, head.Hash);
            await Reconciler.Reconcile(Chain, head, work, now, ct, minimumPosition);
        }
    }

    private sealed class SingleAssetCatalog(AssetDescriptor native, AssetDescriptor? additionalAsset) : IAssetCatalog
    {
        public AssetDescriptor? Find(ChainKey chainKey, AssetId asset) =>
            chainKey == native.ChainKey && asset == native.Id
                ? native
                : additionalAsset is { } additional &&
                  chainKey == additional.ChainKey && asset == additional.Id
                    ? additional
                    : null;
    }
}
