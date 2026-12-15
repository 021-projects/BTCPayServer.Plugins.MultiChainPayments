using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Services;

namespace MultiChainPayments.Tests.TestDoubles;

public sealed class FakeInvoiceGateway : IInvoiceGateway
{
    private readonly Dictionary<string, InvoiceSnapshot> _snapshots = new(StringComparer.Ordinal);
    private readonly List<(string StoreId, string InvoiceId)> _monitored = [];

    public void AddInvoice(InvoiceSnapshot invoice) => _snapshots[invoice.Id] = invoice;

    public void AddMonitored(string storeId, string invoiceId) => _monitored.Add((storeId, invoiceId));

    public Task<IReadOnlyDictionary<string, InvoiceSnapshot>> Load(
        IReadOnlyCollection<string> invoiceIds, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        IReadOnlyDictionary<string, InvoiceSnapshot> result = invoiceIds
            .Where(_snapshots.ContainsKey)
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(id => id, id => _snapshots[id], StringComparer.Ordinal);
        return Task.FromResult(result);
    }

    public Task<IInvoiceWriteSession> LoadForWrites(
        IReadOnlyCollection<string> invoiceIds, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        IReadOnlyDictionary<string, InvoiceSnapshot> snapshots = _snapshots
            .Where(pair => invoiceIds.Contains(pair.Key, StringComparer.Ordinal))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        return Task.FromResult<IInvoiceWriteSession>(new WriteSession(this, snapshots));
    }

    public Task<IReadOnlyList<(string StoreId, string InvoiceId)>> GetMonitoredInvoices(
        TimeSpan lookback, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<(string StoreId, string InvoiceId)>>(_monitored.ToList());
    }

    private sealed class WriteSession(
        FakeInvoiceGateway owner,
        IReadOnlyDictionary<string, InvoiceSnapshot> snapshots) : IInvoiceWriteSession
    {
        public IReadOnlyDictionary<string, InvoiceSnapshot> Snapshots => snapshots;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<bool> AddPayment(
            string invoiceId, string paymentId, PaymentStatus status, DateTimeOffset created,
            VaultPaymentData data, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (!owner._snapshots.TryGetValue(invoiceId, out var invoice) ||
                invoice.Payments.Any(payment => payment.Id == paymentId))
                return Task.FromResult(false);
            owner._snapshots[invoiceId] = invoice with
            {
                Payments = invoice.Payments.Append(new PaymentView(paymentId, status, data)).ToList()
            };
            return Task.FromResult(true);
        }

        public Task UpdatePayment(
            string invoiceId, string paymentId, PaymentStatus status, VaultPaymentData data,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (!owner._snapshots.TryGetValue(invoiceId, out var invoice))
                throw new KeyNotFoundException($"Invoice {invoiceId} was not loaded.");
            owner._snapshots[invoiceId] = invoice with
            {
                Payments = invoice.Payments.Select(payment => payment.Id == paymentId
                    ? new PaymentView(paymentId, status, data)
                    : payment).ToList()
            };
            return Task.CompletedTask;
        }
    }
}
