// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using BTCPayServer.Data;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.MultiChainPayments.Payments;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

/// <summary>The only place that touches BTCPay's invoice and payment services; faked in tests.</summary>
public interface IInvoiceGateway
{
    /// <summary>Reloads invoices with their full payment history (never use a cached copy before matching).</summary>
    Task<IReadOnlyDictionary<string, InvoiceSnapshot>> Load(IReadOnlyCollection<string> invoiceIds, CancellationToken ct = default);

    Task<IInvoiceWriteSession> LoadForWrites(IReadOnlyCollection<string> invoiceIds, CancellationToken ct = default);

    /// <summary>Invoices BTCPay still monitors for ETH (pending, or with pending payments), newer than the lookback.</summary>
    Task<IReadOnlyList<(string StoreId, string InvoiceId)>> GetMonitoredInvoices(TimeSpan lookback, CancellationToken ct = default);

}

public interface IInvoiceWriteSession : IAsyncDisposable
{
    IReadOnlyDictionary<string, InvoiceSnapshot> Snapshots { get; }

    /// <summary>Adds a payment idempotently. Returns false when it already exists or the invoice is gone.</summary>
    Task<bool> AddPayment(string invoiceId, string paymentId, PaymentStatus status, DateTimeOffset created, VaultPaymentData data, CancellationToken ct = default);
    Task UpdatePayment(string invoiceId, string paymentId, PaymentStatus status, VaultPaymentData data, CancellationToken ct = default);
}
