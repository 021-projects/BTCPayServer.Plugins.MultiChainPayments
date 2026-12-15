using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class WatchLifecycleTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-30T00:00:00Z");
    private static readonly DateTimeOffset Expiration = Now.AddHours(-2);

    [Theory]
    [InlineData(InvoiceStatus.New, VaultAssetTier.Active)]
    [InlineData(InvoiceStatus.Processing, VaultAssetTier.Active)]
    [InlineData(InvoiceStatus.Settled, VaultAssetTier.Closed)]
    [InlineData(InvoiceStatus.Invalid, VaultAssetTier.Closed)]
    public void OpenAndTerminalInvoiceStatusesHaveExpectedTiers(InvoiceStatus status, VaultAssetTier expected)
    {
        var decision = WatchLifecycle.Evaluate(
            CreateInvoice(status), [], Now, TimeSpan.FromHours(2));

        Assert.Equal(expected, decision.Tier);
    }

    [Fact]
    public void ExpiredInvoiceUsesMonitoringWindowAndMaximumGraceCap()
    {
        var invoice = CreateInvoice(InvoiceStatus.Expired) with
        {
            MonitoringExpiration = Now.AddDays(1)
        };

        Assert.Equal(Expiration.AddHours(2), WatchLifecycle.GraceEnd(invoice, TimeSpan.FromHours(2)));
        Assert.Equal(VaultAssetTier.Grace,
            WatchLifecycle.Evaluate(invoice, [], Expiration.AddHours(1), TimeSpan.FromHours(2)).Tier);
        Assert.Equal(VaultAssetTier.Closed,
            WatchLifecycle.Evaluate(invoice, [], Expiration.AddHours(2), TimeSpan.FromHours(2)).Tier);
    }

    [Theory]
    [InlineData(InvoiceStatus.Settled)]
    [InlineData(InvoiceStatus.Invalid)]
    public void TerminalInvoiceIsDueForImmediateLifecycleEvaluation(InvoiceStatus status)
    {
        Assert.Equal(Now, WatchLifecycle.NextLifecycleCheckAt(
            CreateInvoice(status), Now, TimeSpan.FromHours(2)));
    }

    [Fact]
    public void ExpiredInvoiceKeepsProcessingPaymentsActiveAfterGrace()
    {
        var invoice = CreateInvoice(InvoiceStatus.Expired);
        var processing = Payment(PaymentStatus.Processing);

        var decision = WatchLifecycle.Evaluate(
            invoice, [processing], Now, TimeSpan.FromHours(1));

        Assert.Equal(VaultAssetTier.Active, decision.Tier);
        Assert.Null(decision.Reason);
    }

    [Fact]
    public void ExpiredInvoiceClosesAsUnpaidOrPartiallyPaid()
    {
        var unpaid = WatchLifecycle.Evaluate(
            CreateInvoice(InvoiceStatus.Expired), [], Now, TimeSpan.FromHours(1));
        var paid = WatchLifecycle.Evaluate(
            CreateInvoice(InvoiceStatus.Expired), [Payment(PaymentStatus.Settled)], Now, TimeSpan.FromHours(1));

        Assert.Equal(CloseReason.ExpiredUnpaid, unpaid.Reason);
        Assert.Equal(CloseReason.ExpiredPartiallyPaid, paid.Reason);
    }

    [Fact]
    public void MissingInvoiceClosesAndSettledInvoiceWaitsForOutstandingPayment()
    {
        var missing = WatchLifecycle.Evaluate(null, [], Now, TimeSpan.Zero);
        var outstanding = WatchLifecycle.Evaluate(
            CreateInvoice(InvoiceStatus.Settled), [Payment(PaymentStatus.Processing)], Now, TimeSpan.Zero);

        Assert.Equal(CloseReason.InvoiceInvalid, missing.Reason);
        Assert.Equal(VaultAssetTier.Active, outstanding.Tier);
    }

    [Fact]
    public void TrackingExpiryAndConfirmationBoundariesAreDeterministic()
    {
        Assert.Equal(Now.AddDays(7), WatchLifecycle.TrackingExpiresAt(default, default, Now));
        Assert.Equal(Now.AddDays(2), WatchLifecycle.TrackingExpiresAt(Now, Now.AddDays(1), Now));
        Assert.True(WatchLifecycle.HasEnoughConfirmations(100, 114, 14));
        Assert.False(WatchLifecycle.HasEnoughConfirmations(100, 113, 14));
    }

    private static InvoiceSnapshot CreateInvoice(InvoiceStatus status) =>
        new("invoice", "store", status, Expiration, Expiration.AddHours(4),
            default, [], Now.AddDays(-1))
        {
            RequiredConfirmations = 0
        };

    private static PaymentView Payment(PaymentStatus status) =>
        new("payment", status, new VaultPaymentData { Address = "address", Asset = "native" });
}
