using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MultiChainPayments.Tests.TestDoubles;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class WatchMaintenanceTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-30T00:00:00Z");
    private static readonly ChainDescriptor Chain = BuiltInChains.Ethereum;

    [Fact]
    public async Task LifecycleSweepKeepsProcessingPaymentsAndClosesUnpaidOrMissingInvoices()
    {
        var watches = new InMemoryVaultAssetStore();
        var invoices = new FakeInvoiceGateway();
        var allocations = new InMemoryVaultStore();
        await AddWatch(watches, "processing-invoice", "processing-address");
        await AddWatch(watches, "unpaid-invoice", "unpaid-address");
        await AddWatch(watches, "missing-invoice", "missing-address");

        var processingPayment = new PaymentView(
            "payment",
            PaymentStatus.Processing,
            new VaultPaymentData { Address = "processing-address", Asset = AssetId.NativeKey });
        invoices.AddInvoice(ExpiredInvoice("processing-invoice", [processingPayment]));
        invoices.AddInvoice(ExpiredInvoice("unpaid-invoice", []));

        var maintenance = CreateMaintenance(watches, allocations, invoices);
        await maintenance.SweepLifecycle(TestContext.Current.CancellationToken);

        var processing = Assert.Single(await watches.GetVaultAssets(
            "store", "processing-invoice", Chain.Key, TestContext.Current.CancellationToken));
        var unpaid = Assert.Single(await watches.GetVaultAssets(
            "store", "unpaid-invoice", Chain.Key, TestContext.Current.CancellationToken));
        var missing = Assert.Single(await watches.GetVaultAssets(
            "store", "missing-invoice", Chain.Key, TestContext.Current.CancellationToken));

        Assert.Equal(VaultAssetTier.Active, processing.Tier);
        Assert.Equal(VaultAssetTier.Closed, unpaid.Tier);
        Assert.Equal(CloseReason.ExpiredUnpaid, unpaid.CloseReason);
        Assert.Equal(VaultAssetTier.Closed, missing.Tier);
        Assert.Equal(CloseReason.InvoiceInvalid, missing.CloseReason);
    }

    [Fact]
    public async Task LifecycleSweepUsesNextCheckInsteadOfTrackingExpiry()
    {
        var watches = new InMemoryVaultAssetStore();
        var invoices = new FakeInvoiceGateway();
        var allocations = new InMemoryVaultStore();
        await AddWatch(watches, "not-due", "not-due-address");
        await AddWatch(watches, "due", "due-address");
        var notDue = Assert.Single(await watches.GetVaultAssets("store", "not-due", Chain.Key));
        notDue.NextLifecycleCheckAt = Now.AddMinutes(1);
        var due = Assert.Single(await watches.GetVaultAssets("store", "due", Chain.Key));
        due.NextLifecycleCheckAt = Now.AddMinutes(-1);
        due.ExpiresAt = Now.AddDays(1);
        await watches.Save(notDue);
        await watches.Save(due);
        invoices.AddInvoice(ExpiredInvoice("not-due", []));
        invoices.AddInvoice(ExpiredInvoice("due", []));

        await CreateMaintenance(watches, allocations, invoices)
            .SweepLifecycle(TestContext.Current.CancellationToken);

        Assert.Equal(VaultAssetTier.Active,
            Assert.Single(await watches.GetVaultAssets("store", "not-due", Chain.Key)).Tier);
        var closed = Assert.Single(await watches.GetVaultAssets("store", "due", Chain.Key));
        Assert.Equal(VaultAssetTier.Closed, closed.Tier);
        Assert.Equal(CloseReason.ExpiredUnpaid, closed.CloseReason);
    }

    [Fact]
    public async Task LifecycleSweepClosesWatchesForRemovedAssets()
    {
        var watches = new InMemoryVaultAssetStore();
        var invoices = new FakeInvoiceGateway();
        var allocations = new InMemoryVaultStore();
        var token = AssetId.FungibleToken(
            "0x3333333333333333333333333333333333333333",
            BTCPayServer.Plugins.MultiChainPayments.Chains.Evm.EvmAddressCodec.Instance);
        await watches.EnsureVaultAssets(
            "store", "removed", Chain.Key, "0x1111111111111111111111111111111111111111",
            [token], Now.AddDays(1), null, TestContext.Current.CancellationToken);

        await CreateMaintenance(watches, allocations, invoices)
            .SweepLifecycle(TestContext.Current.CancellationToken);

        var removed = Assert.Single(await watches.GetVaultAssets("store", "removed", Chain.Key));
        Assert.Equal(VaultAssetTier.Closed, removed.Tier);
        Assert.Equal(CloseReason.AssetRemoved, removed.CloseReason);
    }

    [Fact]
    public async Task BootstrapRebuildsNativeAndTokenWatchesFromMonitoredInvoiceAssets()
    {
        var watches = new InMemoryVaultAssetStore();
        var invoices = new FakeInvoiceGateway();
        var allocations = new InMemoryVaultStore();
        var token = AssetId.FungibleToken(
            "0x3333333333333333333333333333333333333333",
            BTCPayServer.Plugins.MultiChainPayments.Chains.Evm.EvmAddressCodec.Instance);
        const string address = "0x1111111111111111111111111111111111111111";
        invoices.AddInvoice(ExpiredInvoice("invoice", [])
            with
            {
                Status = InvoiceStatus.Processing,
                MultiChainPaymentsAssets =
                [
                    new InvoiceAsset(Chain.Key, AssetId.Native),
                    new InvoiceAsset(Chain.Key, token)
                ]
            });
        invoices.AddMonitored("store", "invoice");
        await allocations.InsertAllocation(new Vault
        {
            StoreId = "store",
            InvoiceId = "invoice",
            ChainKey = Chain.Key,
            Wallet = "wallet",
            Factory = "factory",
            Idx = 0,
            Address = address,
            CreatedAt = Now
        }, TestContext.Current.CancellationToken);

        var maintenance = CreateMaintenance(watches, allocations, invoices);
        await maintenance.Bootstrap(TestContext.Current.CancellationToken);

        var rebuilt = await watches.GetVaultAssets(
            "store", "invoice", Chain.Key, TestContext.Current.CancellationToken);
        Assert.Equal(2, rebuilt.Count);
        Assert.Equal(
            new[] { AssetId.NativeKey, token.Key }.Order(StringComparer.Ordinal),
            rebuilt.Select(watch => watch.Asset).Order(StringComparer.Ordinal));
        Assert.All(rebuilt, watch => Assert.Equal(address, watch.Address));
    }

    [Fact]
    public async Task PruneClosedWatchesRemovesOnlyRowsPastRetention()
    {
        var watches = new InMemoryVaultAssetStore();
        var invoices = new FakeInvoiceGateway();
        var allocations = new InMemoryVaultStore();
        await AddWatch(watches, "old", "old-address");
        await AddWatch(watches, "recent", "recent-address");
        await AddWatch(watches, "old-with-balance", "old-balance-address");
        var old = Assert.Single(await watches.GetVaultAssets("store", "old", Chain.Key));
        var recent = Assert.Single(await watches.GetVaultAssets("store", "recent", Chain.Key));
        var oldWithBalance = Assert.Single(await watches.GetVaultAssets("store", "old-with-balance", Chain.Key));
        old.Tier = VaultAssetTier.Closed;
        old.ClosedAt = Now.AddDays(-31);
        old.CloseReason = CloseReason.Settled;
        recent.Tier = VaultAssetTier.Closed;
        recent.ClosedAt = Now.AddDays(-2);
        recent.CloseReason = CloseReason.Settled;
        oldWithBalance.Tier = VaultAssetTier.Closed;
        oldWithBalance.LastObservedBalance = 1;
        oldWithBalance.ClosedAt = Now.AddDays(-31);
        oldWithBalance.CloseReason = CloseReason.Settled;
        await watches.Save(old);
        await watches.Save(recent);
        await watches.Save(oldWithBalance);

        var maintenance = CreateMaintenance(
            watches, allocations, invoices, new MultiChainPaymentsOptions { ClosedWatchRetentionDays = 30 });
        await maintenance.PruneClosedWatches(TestContext.Current.CancellationToken);

        Assert.Empty(await watches.GetVaultAssets("store", "old", Chain.Key));
        Assert.Single(await watches.GetVaultAssets("store", "recent", Chain.Key));
        Assert.Single(await watches.GetVaultAssets("store", "old-with-balance", Chain.Key));
    }

    private static Task AddWatch(InMemoryVaultAssetStore watches, string invoiceId, string address) =>
        watches.EnsureVaultAssets(
            "store", invoiceId, Chain.Key, address, [AssetId.Native],
            Now.AddDays(-1), null, TestContext.Current.CancellationToken);

    private static InvoiceSnapshot ExpiredInvoice(
        string invoiceId,
        IReadOnlyList<PaymentView> payments) =>
        new(invoiceId, "store", InvoiceStatus.Expired, Now.AddDays(-10), Now.AddDays(-5),
            default, payments, Now.AddDays(-11))
        {
            RequiredConfirmations = Chain.Timing.DefaultConfirmations
        };

    private static WatchMaintenance CreateMaintenance(
        InMemoryVaultAssetStore watches,
        InMemoryVaultStore allocations,
        FakeInvoiceGateway invoices,
        MultiChainPaymentsOptions? options = null) =>
        new(
            watches,
            allocations,
            invoices,
            ChainRegistry.From(new ConfigurationBuilder().Build()),
            new ChainFamilyRegistry([new SimulatedEvmFamily(new ChainSimulator())]),
            new MaintenanceAssetCatalog(),
            options ?? new MultiChainPaymentsOptions(),
            new FakeTimeProvider(Now),
            NullLogger<WatchMaintenance>.Instance);

    private sealed class MaintenanceAssetCatalog : IAssetCatalog
    {
        public AssetDescriptor? Find(ChainKey chainKey, AssetId asset) =>
            chainKey == Chain.Key && asset.IsNative
                ? new AssetDescriptor(
                    chainKey,
                    asset,
                    Chain.Native.Code,
                    Chain.Native.Name,
                    Chain.Native.Symbol,
                    Chain.PaymentMethodIdFor(Chain.Native.Code),
                    Chain.Native.InvoiceDivisibility,
                    Chain.Native.Decimals,
                    null)
                : null;
    }
}
