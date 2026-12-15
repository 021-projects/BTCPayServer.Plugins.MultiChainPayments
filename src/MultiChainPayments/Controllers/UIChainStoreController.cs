// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.MultiChainPayments.Controllers;

[Route("stores/{storeId}/mcpay/{chainKey}")]
[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public sealed class UIChainStoreController(
    StoreRepository storeRepository,
    PaymentMethodHandlerDictionary handlers,
    IChainStoreSettings settings,
    IStoreEndpointStore endpointStore,
    IChainConfigValidator validator,
    IVaultStore allocations,
    IIndexRecovery recovery,
    ChainRegistry chains,
    ChainOptionsRegistry chainOptions,
    // MCPL-AD-COMPONENT-BEGIN
    ISponsorInfoService sponsorInfo,
    // MCPL-AD-COMPONENT-END
    ILogger<UIChainStoreController> logger) : Controller
{
    private static readonly TimeSpan RpcValidationTimeout = TimeSpan.FromSeconds(10);
    private const int RpcValidationRetries = 1;

    private StoreData StoreData => HttpContext.GetStoreData();

    [HttpGet]
    public async Task<IActionResult> Index(string chainKey)
    {
        var store = StoreData;
        if (store is null || !TryGetChain(chainKey, out var chain))
            return NotFound();

        var config = settings.GetConfig(store, chain);
        var endpoint = await endpointStore.GetEndpoint(store.Id, chain.Key, HttpContext.RequestAborted);
        var rpcUrl = config?.RpcUrl;
        if (string.IsNullOrWhiteSpace(rpcUrl))
            rpcUrl = endpoint?.RpcUrl ?? chain.DefaultRpcUrl;

        var vm = new ChainSettingsViewModel
        {
            ChainKey = chain.Key.Value,
            ChainName = chain.DisplayName,
            Enabled = config is not null && settings.IsEnabled(store, chain),
            Wallet = config?.Wallet,
            RpcUrl = rpcUrl,
            RpcHeaders = endpoint?.RpcHeaders,
            MaxLookback = endpoint?.MaxLookback ?? 0,
            RequiredConfirmations = config?.RequiredConfirmations ?? chain.Timing.DefaultConfirmations
        };
        await FillReadOnly(vm, store, config, chain);
        return View("Settings", vm);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Index(string chainKey, ChainSettingsViewModel vm)
    {
        var store = StoreData;
        if (store is null || !TryGetChain(chainKey, out var chain))
            return NotFound();

        var previousConfig = settings.GetConfig(store, chain);
        vm.ChainKey = chain.Key.Value;
        vm.ChainName = chain.DisplayName;
        var recoveryWasRunning = recovery.IsRunning(store.Id, chain.Key);

        if (!ModelState.IsValid)
        {
            await FillReadOnly(vm, store, previousConfig, chain);
            return View("Settings", vm);
        }

        var input = new ChainPaymentMethodConfig
        {
            Wallet = vm.Wallet,
            RpcUrl = vm.RpcUrl,
            RequiredConfirmations = vm.RequiredConfirmations
        };
        ConfigValidationResult result;
        using (RpcExecutionPolicy.LimitRetries(RpcValidationRetries))
        using (var validationTimeout = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted))
        {
            validationTimeout.CancelAfter(RpcValidationTimeout);
            try
            {
                result = await validator.Validate(
                    chain, store.Id, input, previousConfig, vm.RpcHeaders, validationTimeout.Token);
            }
            catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested)
            {
                result = new ConfigValidationResult();
                result.Error(
                    nameof(ChainPaymentMethodConfig.RpcUrl),
                    $"RPC validation timed out after {RpcValidationTimeout.TotalSeconds:0} seconds.");
            }
        }
        HttpContext.RequestAborted.ThrowIfCancellationRequested();
        foreach (var (field, message) in result.Errors)
            ModelState.AddModelError(field switch
            {
                nameof(ChainPaymentMethodConfig.Wallet) => nameof(vm.Wallet),
                nameof(ChainPaymentMethodConfig.RpcUrl) => nameof(vm.RpcUrl),
                nameof(ChainPaymentMethodConfig.RequiredConfirmations) => nameof(vm.RequiredConfirmations),
                "RpcHeaders" => nameof(vm.RpcHeaders),
                _ => string.Empty
            }, message);

        var rpcUrlErrors = result.Errors
            .Where(error => error.Field == nameof(ChainPaymentMethodConfig.RpcUrl))
            .Select(error => error.Message)
            .ToList();
        if (result.Config is null || result.Factory is null ||
            result.Errors.Any(error => error.Field != nameof(ChainPaymentMethodConfig.RpcUrl)))
        {
            await FillReadOnly(vm, store, previousConfig, chain);
            return View("Settings", vm);
        }

        if (await allocations.IsScopeAssignedToAnotherStore(
                store.Id, chain.Key, result.Config.Wallet!, result.Factory!, HttpContext.RequestAborted))
        {
            ModelState.AddModelError(nameof(vm.Wallet), VaultScopeConflictException.ConflictMessage);
            await FillReadOnly(vm, store, previousConfig, chain);
            return View("Settings", vm);
        }

        var newConfig = result.Config;
        if (rpcUrlErrors.Count > 0)
            newConfig.RpcUrl = previousConfig?.RpcUrl;

        var rpcUrlToPersist = newConfig.RpcUrl;
        if (rpcUrlErrors.Count > 0)
        {
            var previousEndpoint = await endpointStore.GetEndpoint(store.Id, chain.Key, HttpContext.RequestAborted);
            rpcUrlToPersist = rpcUrlToPersist ?? previousEndpoint?.RpcUrl ?? chain.DefaultRpcUrl;
        }
        ChainStoreContext? context = null;
        if (Uri.TryCreate(rpcUrlToPersist, UriKind.Absolute, out var parsedRpcUrl))
        {
            context = new ChainStoreContext(
                store.Id, chain, newConfig.Wallet!, result.Factory!, parsedRpcUrl,
                result.RpcHeaders.Headers, vm.MaxLookback);
        }
        var previousState = await allocations.GetScope(store.Id, chain.Key);
        var recoveryRequired = previousState is null || result.WalletChanged ||
                               !string.Equals(previousState.Wallet, newConfig.Wallet, StringComparison.Ordinal) ||
                               previousState.Factory != result.Factory;
        var endpointChanged = false;
        var previousContext = context is null ? null : await settings.GetContext(store.Id, chain.Key);

        try
        {
            if (context is not null)
            {
                await settings.SaveEndpoint(context, HttpContext.RequestAborted);
                endpointChanged = true;
            }

            var blob = store.GetStoreBlob();
            var paymentMethodId = ChainPaymentMethodIds.Native(chain);
            blob.SetExcluded(paymentMethodId, !vm.Enabled);
            store.SetPaymentMethodConfig(handlers[paymentMethodId], newConfig);
            store.SetStoreBlob(blob);
            await storeRepository.UpdateStore(store);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Saving {Chain} settings for store {StoreId} failed", chain.Key, store.Id);
            if (endpointChanged)
            {
                if (previousContext is not null)
                    await RestoreEndpoint(previousContext);
                else
                    await ClearEndpoint(store.Id, chain.Key);
            }
            ModelState.AddModelError(string.Empty, "The settings could not be saved. Nothing was changed.");
            await FillReadOnly(vm, store, previousConfig, chain);
            return View("Settings", vm);
        }

        if (context is not null &&
            (recoveryRequired || recoveryWasRunning || recovery.IsRunning(store.Id, chain.Key)))
            recovery.Trigger(context);

        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = result.Warnings.Count > 0 || rpcUrlErrors.Count > 0
                ? StatusMessageModel.StatusSeverity.Warning
                : StatusMessageModel.StatusSeverity.Success,
            Message = $"{chain.DisplayName} settings saved." +
                      (rpcUrlErrors.Count > 0
                          ? $" The RPC URL was not updated: {string.Join(" ", rpcUrlErrors)}"
                          : "") +
                      (result.Warnings.Count > 0 ? " " + string.Join(" ", result.Warnings) : "")
        });
        return RedirectToAction(nameof(Index), new { storeId = store.Id, chainKey = chain.Key.Value });
    }

    [HttpGet("recovery-status")]
    public IActionResult GetRecoveryStatus(string chainKey)
    {
        var store = StoreData;
        if (store is null || !TryGetChain(chainKey, out var chain))
            return NotFound();

        var status = recovery.GetStatus(store.Id, chain.Key);
        return Json(new
        {
            state = status?.State.ToString().ToLowerInvariant() ?? "idle",
            currentIndex = status?.CurrentIndex,
            nextIndex = status?.NextIndex,
            scanned = status?.Scanned,
            unusedAddressesScanned = status?.UnusedAddressesScanned,
            capReached = status?.CapReached ?? false
        });
    }

    private bool TryGetChain(string key, out ChainDescriptor chain)
    {
        try
        {
            chain = chains.Get(new ChainKey(key));
            return true;
        }
        catch (ArgumentException)
        {
            chain = null!;
            return false;
        }
        catch (System.Collections.Generic.KeyNotFoundException)
        {
            chain = null!;
            return false;
        }
    }

    private async Task RestoreEndpoint(ChainStoreContext previous)
    {
        try
        {
            await settings.SaveEndpoint(previous);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not restore the {Chain} RPC endpoint of store {StoreId}", previous.ChainKey, previous.StoreId);
        }
    }

    private async Task ClearEndpoint(string storeId, ChainKey chainKey)
    {
        try
        {
            await settings.ClearEndpoint(storeId, chainKey);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not clear the {Chain} RPC endpoint of store {StoreId}", chainKey, storeId);
        }
    }

    private async Task FillReadOnly(
        ChainSettingsViewModel vm,
        StoreData store,
        ChainPaymentMethodConfig? config,
        ChainDescriptor chain)
    {
        vm.SavedWallet = config?.Wallet;
        vm.Factory = chainOptions.Get(chain).Deployment.Factory;
        vm.NetworkId = chain.NetworkId;
        var state = await allocations.GetScope(store.Id, chain.Key);
        vm.NextIndex = state?.NextIndex ?? 0;
        vm.RecoveryStatus = recovery.GetStatus(store.Id, chain.Key) is { State: not IndexRecoveryState.Completed } status
            ? status
            : null;
        // MCPL-AD-COMPONENT-BEGIN
        vm.NetworkSponsors = await sponsorInfo.GetNetworkSponsorsAsync(chain.Key.Value, HttpContext.RequestAborted);
        // MCPL-AD-COMPONENT-END
    }
}
