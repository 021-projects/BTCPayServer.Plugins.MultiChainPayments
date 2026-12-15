// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.MultiChainPayments.Payments;

public sealed class VaultPaymentMethodHandler(
    ChainDescriptor chain,
    AssetDescriptor asset,
    IAddressAllocator allocator,
    IChainConfigValidator validator,
    IChainStoreSettings settings,
    ChainFamilyRegistry families,
    TimeProvider timeProvider,
    ILogger<VaultPaymentMethodHandler> logger) : IVaultPaymentMethodHandler
{
    public JsonSerializer Serializer { get; } = BlobSerializer.CreateSerializer().Serializer;
    public PaymentMethodId PaymentMethodId { get; } = new(asset.PaymentMethodId);
    public ChainKey ChainKey => chain.Key;
    public AssetId VaultAsset => asset.Id;

    public Task BeforeFetchingRates(PaymentMethodContext context)
    {
        context.Prompt.Currency = asset.Code;
        context.Prompt.Divisibility = asset.InvoiceDivisibility;
        context.Prompt.RateDivisibility = null;
        context.Prompt.PaymentMethodFee = 0;
        return Task.CompletedTask;
    }

    public async Task ConfigurePrompt(PaymentMethodContext context)
    {
        try
        {
            await ConfigurePromptCore(context);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (PaymentMethodUnavailableException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Configuring {Chain} payment method {PaymentMethodId} failed",
                chain.Key, PaymentMethodId);
            throw new PaymentMethodUnavailableException($"{chain.DisplayName} payment method is temporarily unavailable.");
        }
    }

    private async Task ConfigurePromptCore(PaymentMethodContext context)
    {
        if (asset.Id.IsNative)
        {
            var config = ParseChainConfig(context.PaymentMethodConfig);
            if (!config.IsConfigured)
                throw new PaymentMethodUnavailableException($"{chain.DisplayName} is not configured for this store.");
        }
        else if (!ParseTokenConfig(context.PaymentMethodConfig).Enabled)
        {
            throw new PaymentMethodUnavailableException($"{asset.Code} is not enabled for this store.");
        }

        var storeContext = await settings.GetContext(context.InvoiceEntity.StoreId, chain.Key);
        if (storeContext is null)
            throw new PaymentMethodUnavailableException($"{chain.DisplayName} is not configured for this store.");

        var expiresAt = WatchLifecycle.TrackingExpiresAt(
            context.InvoiceEntity.InvoiceTime, context.InvoiceEntity.ExpirationTime, timeProvider.GetUtcNow());
        var allocation = await allocator.GetOrAllocate(storeContext, context.InvoiceEntity.Id, [asset.Id],
            expiresAt, context.InvoiceEntity.ExpirationTime);

        context.Prompt.Destination = allocation.Address;
        context.Prompt.PaymentMethodFee = 0;
        context.Prompt.Details = JObject.FromObject(new ChainPaymentPromptDetails
        {
            Factory = allocation.Factory,
            NetworkId = chain.NetworkId,
            Index = allocation.Idx,
            Contract = asset.Id.ContractAddress,
            Currency = asset.Code,
            Divisibility = asset.InvoiceDivisibility,
            RealDivisibility = asset.Decimals
        }, Serializer);
        if (!context.TrackedDestinations.Contains(allocation.Address))
            context.TrackedDestinations.Add(allocation.Address);
    }

    public async Task ValidatePaymentMethodConfig(PaymentMethodConfigValidationContext validationContext)
    {
        if (!asset.Id.IsNative)
        {
            try
            {
                var config = ParseTokenConfig(validationContext.Config);
                config.Enabled = true;
                validationContext.Config = JToken.FromObject(config, Serializer);
            }
            catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
            {
                validationContext.ModelState.AddModelError(string.Empty, "Payment method configuration is invalid.");
            }
            return;
        }

        ChainPaymentMethodConfig input;
        ChainPaymentMethodConfig? previous;
        try
        {
            input = ParseChainConfig(validationContext.Config);
            previous = validationContext.PreviousConfig is null
                ? null
                : ParseChainConfig(validationContext.PreviousConfig);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        {
            validationContext.ModelState.AddModelError(string.Empty, "Payment method configuration is invalid.");
            return;
        }

        ConfigValidationResult result;
        try
        {
            var rpcHeaders = await settings.GetRpcHeaders(validationContext.Store.Id, chain.Key);
            result = await validator.Validate(chain, validationContext.Store.Id, input, previous, rpcHeaders);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Validating {Chain} payment method configuration failed", chain.Key);
            validationContext.ModelState.AddModelError(
                string.Empty, "Payment method configuration could not be validated.");
            return;
        }
        foreach (var (field, message) in result.Errors)
            validationContext.ModelState.AddModelError(field, message);
        if (result.Config is not null)
            validationContext.Config = JToken.FromObject(result.Config, Serializer);
    }

    object IPaymentMethodHandler.ParsePaymentMethodConfig(JToken config) =>
        asset.Id.IsNative ? ParseChainConfig(config) : ParseTokenConfig(config);

    object IPaymentMethodHandler.ParsePaymentPromptDetails(JToken details) => ParsePromptDetails(details);
    object IPaymentMethodHandler.ParsePaymentDetails(JToken details) => ParsePaymentDetails(details);

    public ChainPaymentMethodConfig ParseChainConfig(JToken config) =>
        config?.ToObject<ChainPaymentMethodConfig>(Serializer) ??
        throw new FormatException($"Invalid {nameof(ChainPaymentMethodConfig)} config");

    public FungibleTokenStoreConfiguration ParseTokenConfig(JToken config) =>
        config?.ToObject<FungibleTokenStoreConfiguration>(Serializer) ??
        throw new FormatException("Invalid token payment method config");

    public ChainPaymentPromptDetails ParsePromptDetails(JToken details) =>
        details?.ToObject<ChainPaymentPromptDetails>(Serializer) ??
        throw new FormatException("Invalid MultiChainPayments prompt details");

    public VaultPaymentData ParsePaymentDetails(JToken details) =>
        details?.ToObject<VaultPaymentData>(Serializer) ??
        throw new FormatException("Invalid MultiChainPayments payment details");
}
