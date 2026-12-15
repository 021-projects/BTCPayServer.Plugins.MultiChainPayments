// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using BTCPayServer.Data;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using System;
using System.Collections.Generic;
using System.Linq;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Payments;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

/// <summary>One payment of the plugin as seen on the invoice.</summary>
public sealed record PaymentView(string Id, PaymentStatus Status, VaultPaymentData Data);

public sealed record InvoiceAsset(ChainKey ChainKey, AssetId Asset);

/// <summary>What the watcher needs to know about an invoice, with its full payment history.</summary>
public sealed record InvoiceSnapshot(
    string Id,
    string StoreId,
    InvoiceStatus Status,
    DateTimeOffset ExpirationTime,
    DateTimeOffset MonitoringExpiration,
    SpeedPolicy SpeedPolicy,
    IReadOnlyList<PaymentView> Payments,
    DateTimeOffset InvoiceTime = default)
{
    public required int RequiredConfirmations { get; init; }
    public IReadOnlyList<InvoiceAsset> MultiChainPaymentsAssets { get; init; } = [];

    public IEnumerable<PaymentView> PaymentsOf(string address, string assetKey) =>
        Payments.Where(p => string.Equals(p.Data.Address, address, StringComparison.Ordinal) && p.Data.Asset == assetKey);
}

public readonly record struct LifecycleDecision(VaultAssetTier Tier, CloseReason? Reason)
{
    public bool IsClosed => Tier == VaultAssetTier.Closed;
}

/// <summary>Pure tier transitions, reusing BTCPay's own expiry and monitoring settings.</summary>
public static class WatchLifecycle
{
    /// <summary>
    /// Active: invoice New/Processing (or Settled with unsettled payments left). Grace: Expired and still inside
    /// the monitoring window (capped by <paramref name="maxGrace"/>). Closed otherwise. A missing invoice is closed
    /// as <see cref="CloseReason.InvoiceInvalid"/>.
    /// </summary>
    public static LifecycleDecision Evaluate(InvoiceSnapshot? invoice, IEnumerable<PaymentView> watchPayments, DateTimeOffset now, TimeSpan maxGrace)
    {
        if (invoice is null)
            return new(VaultAssetTier.Closed, CloseReason.InvoiceInvalid);

        var payments = watchPayments.ToList();
        var live = payments.Where(p => p.Status != PaymentStatus.Unaccounted).ToList();

        switch (invoice.Status)
        {
            case InvoiceStatus.New:
            case InvoiceStatus.Processing:
                return new(VaultAssetTier.Active, null);
            case InvoiceStatus.Settled:
                return live.All(p => p.Status == PaymentStatus.Settled)
                    ? new(VaultAssetTier.Closed, CloseReason.Settled)
                    : new(VaultAssetTier.Active, null);
            case InvoiceStatus.Invalid:
                return new(VaultAssetTier.Closed, CloseReason.InvoiceInvalid);
            default: // Expired
                var end = GraceEnd(invoice, maxGrace);
                if (now < end)
                    return new(VaultAssetTier.Grace, null);
                // Payments still awaiting confirmations must finish settling before the watch is closed.
                if (live.Any(p => p.Status == PaymentStatus.Processing))
                    return new(VaultAssetTier.Active, null);
                return new(VaultAssetTier.Closed, live.Count > 0 ? CloseReason.ExpiredPartiallyPaid : CloseReason.ExpiredUnpaid);
        }
    }

    public static DateTimeOffset GraceEnd(InvoiceSnapshot invoice, TimeSpan maxGrace)
    {
        var cap = invoice.ExpirationTime + maxGrace;
        return invoice.MonitoringExpiration < cap ? invoice.MonitoringExpiration : cap;
    }

    public static DateTimeOffset NextLifecycleCheckAt(InvoiceSnapshot invoice, DateTimeOffset now, TimeSpan maxGrace) =>
        invoice.Status switch
        {
            InvoiceStatus.New or InvoiceStatus.Processing =>
                invoice.ExpirationTime <= now ? now : invoice.ExpirationTime,
            InvoiceStatus.Expired => GraceEnd(invoice, maxGrace) <= now ? now : GraceEnd(invoice, maxGrace),
            _ => now
        };

    public static DateTimeOffset TrackingExpiresAt(DateTimeOffset invoiceTime, DateTimeOffset expirationTime, DateTimeOffset now)
    {
        if (invoiceTime == default || expirationTime <= invoiceTime || expirationTime == DateTimeOffset.MaxValue)
            return (invoiceTime == default ? now : invoiceTime).AddDays(7);
        return invoiceTime + (expirationTime - invoiceTime) * 2;
    }

    public static bool HasEnoughConfirmations(long seenBlock, long headBlock, int requiredConfirmations) =>
        headBlock - seenBlock >= requiredConfirmations;

    public static void Close(VaultAsset watch, CloseReason? reason, DateTimeOffset now)
    {
        var nextTier = watch.LastObservedBalance > 0 ? VaultAssetTier.Dormant : VaultAssetTier.Closed;
        if (watch.Tier != nextTier || watch.ClosedAt is null)
            watch.ClosedAt = now;
        watch.Tier = nextTier;
        watch.CloseReason = reason;
    }

}
