// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Globalization;
using System.Text;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.MultiChainPayments.Payments;

public sealed class VaultPaymentLinkExtension(
    ChainDescriptor chain,
    AssetDescriptor asset,
    IPaymentLinkBuilder builder) : IPaymentLinkExtension
{
    public PaymentMethodId PaymentMethodId { get; } = new(asset.PaymentMethodId);

    public string? GetPaymentLink(PaymentPrompt prompt, IUrlHelper? urlHelper)
    {
        var networkId = prompt.Details?.Value<ulong?>("networkId") ??
                        prompt.Details?.Value<ulong?>("NetworkId");
        var due = BaseUnitConverter.ToUnitsCeiling(prompt.Calculate().Due, asset.Decimals);
        return builder.Build(chain, asset, prompt.Destination, networkId is > 0 ? networkId : null, due);
    }
}

public sealed class VaultCheckoutModelExtension(
    AssetDescriptor asset,
    IPaymentLinkExtension paymentLinkExtension) : ICheckoutModelExtension
{
    public PaymentMethodId PaymentMethodId { get; } = new(asset.PaymentMethodId);
    public string Image => asset.Icon is { } icon && icon.StartsWith("data:", StringComparison.Ordinal)
        ? icon
        : $"data:image/svg+xml;base64,{Convert.ToBase64String(Encoding.UTF8.GetBytes(asset.Icon ?? ""))}";
    public string Badge => "";

    public void ModifyCheckoutModel(CheckoutModelContext context)
    {
        if (context.Handler?.PaymentMethodId != PaymentMethodId)
            return;

        context.Model.CheckoutBodyComponentName = BitcoinCheckoutModelExtension.CheckoutBodyComponentName;
        context.Model.InvoiceBitcoinUrl = paymentLinkExtension.GetPaymentLink(context.Prompt, context.UrlHelper);
        context.Model.InvoiceBitcoinUrlQR = context.Model.InvoiceBitcoinUrl;
        context.Model.ShowPayInWalletButton = false;
        context.Model.PaymentMethodCurrency = asset.Code;
    }
}

public sealed class ChainTransactionLinkProvider(string blockExplorerLink, ITxHashFormat hashes)
    : DefaultTransactionLinkProvider(blockExplorerLink)
{
    public override string? GetTransactionLink(string paymentId)
    {
        if (string.IsNullOrEmpty(BlockExplorerLink))
            return null;
        var separator = paymentId.LastIndexOf(':');
        var transactionHash = separator < 0 ? paymentId : paymentId[(separator + 1)..];
        return hashes.IsValid(transactionHash)
            ? string.Format(CultureInfo.InvariantCulture, BlockExplorerLink, transactionHash)
            : null;
    }
}
