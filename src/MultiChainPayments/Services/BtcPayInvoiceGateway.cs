// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using Newtonsoft.Json;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public sealed class BtcPayInvoiceGateway(
    InvoiceRepository invoiceRepository,
    PaymentService paymentService,
    PaymentMethodHandlerDictionary handlers,
    IAssetCatalog assets,
    ChainRegistry chainRegistry,
    IChainStoreSettings settings,
    EventAggregator eventAggregator,
    TimeProvider timeProvider,
    ILogger<BtcPayInvoiceGateway> logger) : IInvoiceGateway
{
    public async Task<IReadOnlyDictionary<string, InvoiceSnapshot>> Load(
        IReadOnlyCollection<string> invoiceIds,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, InvoiceSnapshot>();
        if (invoiceIds.Count == 0)
            return result;

        var entities = await invoiceRepository.GetInvoices(invoiceIds.ToArray());
        foreach (var e in entities)
            result[e.Id] = await ToSnapshot(e);
        return result;
    }

    public async Task<IInvoiceWriteSession> LoadForWrites(
        IReadOnlyCollection<string> invoiceIds,
        CancellationToken ct = default)
    {
        var snapshots = new Dictionary<string, InvoiceSnapshot>();
        var entitiesById = new Dictionary<string, InvoiceEntity>(StringComparer.Ordinal);
        if (invoiceIds.Count > 0)
        {
            var entities = await invoiceRepository.GetInvoices(invoiceIds.ToArray());
            foreach (var entity in entities)
            {
                entitiesById[entity.Id] = entity;
                snapshots[entity.Id] = await ToSnapshot(entity);
            }
        }
        return new WriteSession(this, snapshots, entitiesById);
    }

    private sealed class WriteSession(
        BtcPayInvoiceGateway owner,
        IReadOnlyDictionary<string, InvoiceSnapshot> snapshots,
        Dictionary<string, InvoiceEntity> entities) : IInvoiceWriteSession
    {
        public IReadOnlyDictionary<string, InvoiceSnapshot> Snapshots { get; } = snapshots;

        public Task<bool> AddPayment(
            string invoiceId,
            string paymentId,
            PaymentStatus status,
            DateTimeOffset created,
            VaultPaymentData data,
            CancellationToken ct = default) =>
            owner.AddPayment(entities, invoiceId, paymentId, status, created, data, ct);

        public Task UpdatePayment(
            string invoiceId,
            string paymentId,
            PaymentStatus status,
            VaultPaymentData data,
            CancellationToken ct = default) =>
            owner.UpdatePayment(entities, invoiceId, paymentId, status, data, ct);

        public ValueTask DisposeAsync()
        {
            entities.Clear();
            return ValueTask.CompletedTask;
        }
    }

    private async Task<InvoiceSnapshot> ToSnapshot(InvoiceEntity e)
    {
        var payments = new List<PaymentView>();
        foreach (var p in e.GetPayments(false).Where(p => IsMultiChainPaymentsMethod(p.PaymentMethodId)))
        {
            try
            {
                var data = (VaultPaymentData)handlers[p.PaymentMethodId].ParsePaymentDetails(p.Details);
                NormalizePaymentData(data, p.PaymentMethodId.ToString());
                payments.Add(new PaymentView(p.Id, p.Status, data));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not parse details of payment {PaymentId}", p.Id);
            }
        }
        var assets = e.GetPaymentPrompts()
            .Select(ResolveInvoiceAsset)
            .Where(asset => asset is not null)
            .Select(asset => asset!)
            .Distinct()
            .ToList();
        var chainKey = assets.FirstOrDefault()?.ChainKey ?? chainRegistry.Chains.First().Key;
        var requiredConfirmations = await settings.GetRequiredConfirmations(e.StoreId, chainKey);
        return new InvoiceSnapshot(e.Id, e.StoreId, e.Status, e.ExpirationTime, e.MonitoringExpiration, e.SpeedPolicy, payments, e.InvoiceTime)
        {
            RequiredConfirmations = requiredConfirmations,
            MultiChainPaymentsAssets = assets
        };
    }

    private InvoiceAsset? ResolveInvoiceAsset(PaymentPrompt prompt)
    {
        if (handlers.TryGetValue(prompt.PaymentMethodId, out var handler) &&
            handler is IVaultPaymentMethodHandler vaultHandler)
            return new InvoiceAsset(vaultHandler.ChainKey, vaultHandler.VaultAsset);

        var nativeChain = chainRegistry.Chains.FirstOrDefault(chain =>
            ChainPaymentMethodIds.Native(chain) == prompt.PaymentMethodId);
        if (nativeChain is not null)
            return new InvoiceAsset(nativeChain.Key, AssetId.Native);

        try
        {
            var details = prompt.Details?.ToObject<ChainPaymentPromptDetails>();
            var chain = details is null
                ? null
                : chainRegistry.FindByNetworkId(details.NetworkId);
            return details?.Contract is not { Length: > 0 } contract || chain is null
                ? null
                : new InvoiceAsset(
                    chain.Key,
                    AssetId.FungibleToken(contract, ChainAddressCodecs.Get(chain.Family)));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            logger.LogWarning(ex, "Could not derive a watched asset from invoice prompt {PaymentMethodId}", prompt.PaymentMethodId);
            return null;
        }
    }

    private async Task<bool> AddPayment(
        IReadOnlyDictionary<string, InvoiceEntity> entities,
        string invoiceId,
        string paymentId,
        PaymentStatus status,
        DateTimeOffset created,
        VaultPaymentData data,
        CancellationToken ct)
    {
        if (!entities.TryGetValue(invoiceId, out var entity))
        {
            logger.LogWarning("Invoice {InvoiceId} was not loaded before adding payment {PaymentId}", invoiceId, paymentId);
            return false;
        }

        var methodId = PaymentMethodId.TryParse(data.PaymentMethodId);
        if (methodId is null)
        {
            logger.LogError("Payment method ID {PaymentMethodId} of payment {PaymentId} is invalid; refusing to add it",
                data.PaymentMethodId, paymentId);
            return false;
        }
        var descriptor = ResolveDescriptor(methodId);
        var decimals = data.RealDivisibility ?? descriptor?.Decimals;
        var currency = data.Currency ?? descriptor?.Code;
        if (decimals is null || string.IsNullOrWhiteSpace(currency))
        {
            logger.LogError("Payment {PaymentId} has no usable asset metadata; refusing to add it", paymentId);
            return false;
        }
        if (!BaseUnitConverter.TryToDecimal(data.AmountUnits, decimals.Value, out var amount))
        {
            logger.LogError("Amount of payment {PaymentId} cannot be represented exactly; refusing to add it", paymentId);
            return false;
        }
        var handler = handlers[methodId];
        var paymentData = new PaymentData
        {
            Status = status,
            Amount = amount,
            Created = created,
            Id = paymentId,
            Currency = currency,
            InvoiceDataId = invoiceId
        }.Set(entity, handler, data);

        var payment = await paymentService.AddPayment(paymentData, [paymentId]);
        if (payment is null)
            return false;

        logger.LogInformation("Invoice {InvoiceId} received payment {PaymentValue} {Currency} {PaymentId}",
            entity.Id, payment.Value, payment.Currency, payment.Id);
        eventAggregator.Publish(new InvoiceEvent(entity, InvoiceEvent.ReceivedPayment) { Payment = payment });
        return true;
    }

    private async Task UpdatePayment(
        IReadOnlyDictionary<string, InvoiceEntity> entities,
        string invoiceId,
        string paymentId,
        PaymentStatus status,
        VaultPaymentData data,
        CancellationToken ct)
    {
        if (!entities.TryGetValue(invoiceId, out var entity))
        {
            logger.LogWarning("Invoice {InvoiceId} was not loaded before updating payment {PaymentId}", invoiceId, paymentId);
            return;
        }

        var methodId = PaymentMethodId.TryParse(data.PaymentMethodId);
        if (methodId is null)
        {
            logger.LogError("Payment method ID {PaymentMethodId} of payment {PaymentId} is invalid; refusing to update it",
                data.PaymentMethodId, paymentId);
            return;
        }
        var payment = entity.GetPayments(false).FirstOrDefault(p => p.Id == paymentId && p.PaymentMethodId == methodId);
        if (payment is null)
            return;
        payment.Status = status;
        payment.SetDetails(handlers[methodId], data);
        await paymentService.UpdatePayments([payment]);
        eventAggregator.Publish(new InvoiceNeedUpdateEvent(invoiceId));
    }

    public async Task<IReadOnlyList<(string StoreId, string InvoiceId)>> GetMonitoredInvoices(TimeSpan lookback, CancellationToken ct = default)
    {
        var since = timeProvider.GetUtcNow() - lookback;
        var relevantMethods = handlers
            .Where(handler => handler is IVaultPaymentMethodHandler)
            .Select(handler => handler.PaymentMethodId)
            .ToArray();
        var result = new Dictionary<string, (string StoreId, string InvoiceId)>();
        foreach (var method in relevantMethods)
        {
            var invoices = await invoiceRepository.GetMonitoredInvoices(method, ct);
            foreach (var invoice in invoices.Where(i => i.InvoiceTime >= since))
                result.TryAdd(invoice.Id, (invoice.StoreId, invoice.Id));
        }
        return result.Values.ToList();
    }

    private bool IsMultiChainPaymentsMethod(PaymentMethodId paymentMethodId) =>
        handlers.TryGetValue(paymentMethodId, out var handler) && handler is IVaultPaymentMethodHandler;

    private void NormalizePaymentData(VaultPaymentData data, string? paymentMethodId)
    {
        data.PaymentMethodId ??= paymentMethodId;
        var methodId = PaymentMethodId.TryParse(data.PaymentMethodId);
        if (methodId is null || !handlers.TryGetValue(methodId, out var handler) ||
            handler is not IVaultPaymentMethodHandler vaultHandler)
            return;

        if (string.Equals(data.Asset, AssetId.LegacyNativeKey, StringComparison.OrdinalIgnoreCase))
            data.Asset = AssetId.NativeKey;
        var descriptor = assets.Find(vaultHandler.ChainKey, vaultHandler.VaultAsset);
        if (descriptor is null)
            return;
        data.Asset = descriptor.Id.Key;
        data.Currency ??= descriptor.Code;
        data.Divisibility ??= descriptor.InvoiceDivisibility;
        data.RealDivisibility ??= descriptor.Decimals;
        data.PaymentMethodId = methodId.ToString();
    }

    private AssetDescriptor? ResolveDescriptor(PaymentMethodId paymentMethodId) =>
        handlers.TryGetValue(paymentMethodId, out var handler) && handler is IVaultPaymentMethodHandler vaultHandler
            ? assets.Find(vaultHandler.ChainKey, vaultHandler.VaultAsset)
            : null;

}
