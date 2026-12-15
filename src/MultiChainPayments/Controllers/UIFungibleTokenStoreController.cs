// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.MultiChainPayments.Controllers;

[Route("stores/{storeId}/mcpay/{chainKey}/tokens")]
[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public class UIFungibleTokenStoreController(
    StoreRepository stores,
    PaymentMethodHandlerDictionary handlers,
    FungibleTokenCatalog catalog,
    ChainRegistry chainRegistry,
    IChainStoreSettings settings,
    // MCPL-AD-COMPONENT-BEGIN
    ISponsorInfoService sponsorInfo
    // MCPL-AD-COMPONENT-END
    ) : Controller
{
    private StoreData StoreData => HttpContext.GetStoreData();

    [HttpGet]
    public async Task<IActionResult> ListTokens(string chainKey)
    {
        var store = StoreData;
        if (store is null)
            return NotFound();
        if (!TryGetChain(chainKey, out var chain))
            return NotFound();

        var excluded = store.GetStoreBlob().GetExcludedPaymentMethods();
        var vm = new FungibleTokenStoreViewModel
        {
            Chain = chain,
            // MCPL-AD-COMPONENT-BEGIN
            SponsoredTokens = await sponsorInfo.GetTokenSponsorsAsync(chain.Key.Value, HttpContext.RequestAborted)
            // MCPL-AD-COMPONENT-END
        };
        foreach (var token in catalog.GetTokens().Where(token => token.ChainKey == chain.Key.Value))
        {
            var paymentMethodId = FungibleTokenConfiguration.GetPaymentMethodId(chain.Key, token.Code);
            var registered = handlers.Support(paymentMethodId);
            var existing = registered
                ? store.GetPaymentMethodConfig<FungibleTokenStoreConfiguration>(paymentMethodId, handlers)
                : null;
            vm.Tokens.Add(new FungibleTokenStoreViewModel.Item
            {
                Configuration = token,
                Enabled = existing?.Enabled == true && !excluded.Match(paymentMethodId),
                Registered = registered
            });
        }

        return View("ListTokens", vm);
    }

    [HttpPost("{code}")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> SetEnabled(string chainKey, string code, bool enabled)
    {
        var store = StoreData;
        if (store is null)
            return NotFound();
        if (!TryGetChain(chainKey, out var chain))
            return NotFound();

        var token = catalog.GetTokens().FirstOrDefault(t =>
            t.ChainKey == chain.Key.Value &&
            string.Equals(t.Code, code, StringComparison.OrdinalIgnoreCase));
        if (token is null)
            return NotFound();
        if (await settings.GetContext(store.Id, chain.Key) is null)
            return BadRequest($"Configure {chain.DisplayName} before enabling its tokens.");

        var paymentMethodId = FungibleTokenConfiguration.GetPaymentMethodId(chain.Key, token.Code);
        if (!handlers.TryGetValue(paymentMethodId, out var handler) ||
            handler is not IVaultPaymentMethodHandler tokenHandler || tokenHandler.VaultAsset.IsNative)
        {
            TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Severity = StatusMessageModel.StatusSeverity.Warning,
                Message = "Restart BTCPay Server before enabling this token payment method."
            });
            return RedirectToAction(nameof(ListTokens), new { storeId = store.Id, chainKey });
        }

        var config = store.GetPaymentMethodConfig<FungibleTokenStoreConfiguration>(paymentMethodId, handlers) ??
                     new FungibleTokenStoreConfiguration();
        config.Enabled = enabled;
        store.SetPaymentMethodConfig(tokenHandler, config);
        var blob = store.GetStoreBlob();
        blob.SetExcluded(paymentMethodId, !enabled);
        store.SetStoreBlob(blob);
        await stores.UpdateStore(store);

        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Success,
            Message = enabled ? $"{token.Name} is now enabled." : $"{token.Name} is now disabled."
        });
        return RedirectToAction(nameof(ListTokens), new { storeId = store.Id, chainKey });
    }

    [HttpPost("toggle")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Toggle(string chainKey, List<string>? selectedTokens, bool? enabled)
    {
        var store = StoreData;
        if (store is null)
            return NotFound();
        if (!TryGetChain(chainKey, out var chain))
            return NotFound();

        if (enabled is null)
        {
            TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Severity = StatusMessageModel.StatusSeverity.Warning,
                Message = "Select whether to enable or disable the selected tokens."
            });
            return RedirectToAction(nameof(ListTokens), new { storeId = store.Id, chainKey });
        }

        var selectedCodes = selectedTokens?
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
        if (selectedCodes.Count == 0)
        {
            TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Severity = StatusMessageModel.StatusSeverity.Warning,
                Message = "Select at least one token."
            });
            return RedirectToAction(nameof(ListTokens), new { storeId = store.Id, chainKey });
        }

        var tokens = catalog.GetTokens().Where(token => token.ChainKey == chain.Key.Value).ToList();
        var selected = tokens
            .Where(token => selectedCodes.Contains(token.Code, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (selected.Count != selectedCodes.Count)
        {
            TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Severity = StatusMessageModel.StatusSeverity.Warning,
                Message = "One or more selected tokens could not be found."
            });
            return RedirectToAction(nameof(ListTokens), new { storeId = store.Id, chainKey });
        }

        if (await settings.GetContext(store.Id, chain.Key) is null)
            return BadRequest($"Configure {chain.DisplayName} before enabling its tokens.");

        var blob = store.GetStoreBlob();
        foreach (var token in selected)
        {
            var paymentMethodId = FungibleTokenConfiguration.GetPaymentMethodId(chain.Key, token.Code);
            if (!handlers.TryGetValue(paymentMethodId, out var handler) ||
                handler is not IVaultPaymentMethodHandler tokenHandler || tokenHandler.VaultAsset.IsNative)
            {
                TempData.SetStatusMessageModel(new StatusMessageModel
                {
                    Severity = StatusMessageModel.StatusSeverity.Warning,
                    Message = "Restart BTCPay Server before changing the selected token payment methods."
                });
                return RedirectToAction(nameof(ListTokens), new { storeId = store.Id, chainKey });
            }

            var config = store.GetPaymentMethodConfig<FungibleTokenStoreConfiguration>(paymentMethodId, handlers) ??
                         new FungibleTokenStoreConfiguration();
            config.Enabled = enabled.Value;
            store.SetPaymentMethodConfig(tokenHandler, config);
            blob.SetExcluded(paymentMethodId, !enabled.Value);
        }
        store.SetStoreBlob(blob);
        await stores.UpdateStore(store);

        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Success,
            Message = $"{selected.Count} token(s) {(enabled.Value ? "enabled" : "disabled")}."
        });
        return RedirectToAction(nameof(ListTokens), new { storeId = store.Id, chainKey });
    }

    private bool TryGetChain(string key, out ChainDescriptor chain)
    {
        try
        {
            chain = chainRegistry.Get(new ChainKey(key));
            return true;
        }
        catch (ArgumentException)
        {
            chain = null!;
            return false;
        }
        catch (KeyNotFoundException)
        {
            chain = null!;
            return false;
        }
    }
}

public sealed class FungibleTokenStoreViewModel
{
    public required ChainDescriptor Chain { get; set; }
    public List<Item> Tokens { get; set; } = [];
    // MCPL-AD-COMPONENT-BEGIN
    public SponsoredTokensPartialViewModel SponsoredTokens { get; set; } =
        new("Recommended Tokens", "Discover another payment option for your customers.", [], "Sponsored placements.");
    // MCPL-AD-COMPONENT-END

    public sealed class Item
    {
        public FungibleTokenConfiguration Configuration { get; set; } = null!;
        public bool Enabled { get; set; }
        public bool Registered { get; set; }
    }
}
