// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Plugins.MultiChainPayments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using BTCPayServer.Services.Rates;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.MultiChainPayments.Controllers;

[Route("server/mcpay/fungible-tokens")]
[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public class UIFungibleTokenServerController(
    PaymentMethodHandlerDictionary handlers,
    CurrencyNameTable currencies,
    FungibleTokenCatalog tokenCatalog,
    IVaultAssetStore watches,
    ChainRegistry chainRegistry,
    IFungibleTokenCatalogTransferService tokenTransferService,
    IFungibleTokenMetadataReader metadataReader,
    // MCPL-AD-COMPONENT-BEGIN
    ISponsorInfoService sponsorInfo
    // MCPL-AD-COMPONENT-END
    ) : Controller
{
    private const string RestartRequiredTempDataKey = "FungibleTokenCatalogRestartRequired";

    [HttpGet]
    public async Task<IActionResult> ListTokens()
    {
        var catalog = await tokenCatalog.Load();
        var viewModel = await BuildListTokensViewModel(catalog);
        viewModel.RequiresRestart = TempData.TryGetValue(RestartRequiredTempDataKey, out var requiresRestart) &&
                                    requiresRestart is true;
        return View("ListTokens", viewModel);
    }

    [HttpPost("import")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(16 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 16 * 1024 * 1024)]
    public async Task<IActionResult> Import(IFormFile? file, CancellationToken cancellationToken)
    {
        if (file is null || file.Length == 0)
            ModelState.AddModelError(string.Empty, "Select a JSON token catalog to import.");

        if (ModelState.IsValid)
        {
            using var reader = new StreamReader(file!.OpenReadStream());
            var json = await reader.ReadToEndAsync(cancellationToken);
            var result = await tokenTransferService.ImportJsonAsync(json, cancellationToken);
            if (result.Succeeded)
            {
                TempData.SetStatusMessageModel(new StatusMessageModel
                {
                    Severity = StatusMessageModel.StatusSeverity.Success,
                    Message = $"{result.ImportedCount} fungible token(s) imported."
                });
                MarkRestartRequired();
                return RedirectToAction(nameof(ListTokens));
            }

            foreach (var error in result.Errors)
                ModelState.AddModelError(string.Empty, error);
        }

        var catalog = await tokenCatalog.Load();
        return View("ListTokens", await BuildListTokensViewModel(catalog));
    }

    [HttpPost("export")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Export(List<long>? selectedTokens)
    {
        if (selectedTokens is not { Count: > 0 })
            ModelState.AddModelError(string.Empty, "Select at least one token to export.");

        var catalog = await tokenCatalog.Load();
        var selectedIds = selectedTokens?.ToHashSet() ?? [];
        var selected = catalog.Tokens.Where(token => selectedIds.Contains(token.Id)).ToList();

        if (selected.Count == 0)
            ModelState.AddModelError(string.Empty, "No selected tokens were found in the catalog.");
        if (!ModelState.IsValid)
            return View("ListTokens", await BuildListTokensViewModel(catalog));

        var json = tokenTransferService.ExportJson(selected);
        return File(Encoding.UTF8.GetBytes(json), "application/json", "fungible-tokens.json");
    }

    [HttpPost("delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteSelected(List<long>? selectedTokens)
    {
        var catalog = await tokenCatalog.Load();
        if (selectedTokens is not { Count: > 0 })
        {
            ModelState.AddModelError(string.Empty, "Select at least one token to delete.");
            return View("ListTokens", await BuildListTokensViewModel(catalog));
        }

        var selectedIds = selectedTokens.ToHashSet();
        var selected = catalog.Tokens.Where(token => selectedIds.Contains(token.Id)).ToList();

        if (selected.Count == 0)
            ModelState.AddModelError(string.Empty, "No selected tokens were found in the catalog.");
        if (!ModelState.IsValid)
            return View("ListTokens", await BuildListTokensViewModel(catalog));

        foreach (var token in selected)
        {
            if (await HasTokenReferences(token))
            {
                ModelState.AddModelError(string.Empty, "Selected tokens cannot be deleted while watches or payments reference them.");
                return View("ListTokens", await BuildListTokensViewModel(catalog));
            }
        }

        var selectedSet = selected.ToHashSet();
        catalog.Tokens.RemoveAll(token => selectedSet.Contains(token));
        await tokenCatalog.Save(catalog);
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Success,
            Message = $"{selected.Count} fungible token(s) deleted."
        });
        MarkRestartRequired();
        return RedirectToAction(nameof(ListTokens));
    }

    [HttpPost("delete/{id:long}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(long id)
    {
        var catalog = await tokenCatalog.Load();
        var tokenIndex = catalog.Tokens.FindIndex(t => t.Id == id);
        if (tokenIndex < 0)
            return NotFound();

        var token = catalog.Tokens[tokenIndex];
        if (await HasTokenReferences(token))
        {
            ModelState.AddModelError(string.Empty, "This token cannot be deleted while watches or payments reference it.");
            return View("ListTokens", await BuildListTokensViewModel(catalog));
        }

        catalog.Tokens.RemoveAt(tokenIndex);
        await tokenCatalog.Save(catalog);
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Success,
            Message = "Fungible token deleted."
        });
        MarkRestartRequired();
        return RedirectToAction(nameof(ListTokens));
    }

    [HttpGet("create")]
    public IActionResult Create()
    {
        var vm = new FungibleTokenCatalogViewModel();
        PopulateChainOptions(vm);
        return View(vm);
    }

    [HttpPost("create")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(FungibleTokenCatalogViewModel vm)
    {
        var token = ToCatalogEntry(vm);
        var normalized = FungibleTokenCatalog.TryNormalize(token, chainRegistry, out var error);
        if (!normalized)
            ModelState.AddModelError(string.Empty, error!);

        var catalog = await tokenCatalog.Load();
        if (normalized)
            ValidateTokenUniqueness(token, catalog);

        if (ModelState.IsValid)
        {
            await ValidateContractAddresses(token, addressModelKey: "Addresses");
            if (ModelState.IsValid)
            {
                ValidateDivisibility(token);
                if (ModelState.IsValid)
                {
                    catalog.Tokens.Add(token);
                    await tokenCatalog.Save(catalog);
                    SetSavedMessage();
                    return RedirectToAction(nameof(ListTokens));
                }
            }
        }

        PopulateChainOptions(vm);
        return View(vm);
    }

    [HttpGet("edit/{id:long}")]
    public async Task<IActionResult> Edit(long id)
    {
        var catalog = await tokenCatalog.Load();
        var token = catalog.Tokens.FirstOrDefault(candidate => candidate.Id == id);
        if (token is null)
            return NotFound();

        var hasInvoiceReferences = await HasTokenReferences(token);
        var vm = token.CopyTo(new FungibleTokenCatalogViewModel
        {
            Id = token.Id,
            Divisibility = token.Divisibility,
            DivisibilityLocked = hasInvoiceReferences,
            CodeLocked = hasInvoiceReferences
        });
        PopulateChainOptions(vm, token, hasInvoiceReferences);
        return View(vm);
    }

    [HttpPost("edit/{id:long}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(long id, FungibleTokenCatalogViewModel vm)
    {
        var catalog = await tokenCatalog.Load();
        var tokenIndex = catalog.Tokens.FindIndex(t => t.Id == id);
        if (tokenIndex < 0)
            return NotFound();

        var existing = catalog.Tokens[tokenIndex];
        var hasInvoiceReferences = await HasTokenReferences(existing);
        var token = ToCatalogEntry(vm);
        token.Id = existing.Id;
        PreserveDisabledAddresses(token, existing);
        if (hasInvoiceReferences)
        {
            PreserveExistingAddresses(token, existing);
            token.Code = existing.Code;
            vm.Code = existing.Code;
            ModelState.Remove(nameof(vm.Code));
            token.Divisibility = existing.Divisibility;
            vm.Divisibility = existing.Divisibility;
            ModelState.Remove(nameof(vm.Divisibility));
        }
        var normalized = FungibleTokenCatalog.TryNormalize(token, chainRegistry, out var error);
        if (!normalized)
            ModelState.AddModelError(string.Empty, error!);

        if (normalized)
            ValidateTokenUniqueness(token, catalog, existing);

        if (ModelState.IsValid)
        {
            await ValidateContractAddresses(token, existing, "Addresses");
            ValidateDivisibility(token);
        }

        if (ModelState.IsValid)
        {
            catalog.Tokens[tokenIndex] = token;
            await tokenCatalog.Save(catalog);
            SetSavedMessage();
            return RedirectToAction(nameof(ListTokens));
        }

        vm.Id = existing.Id;
        vm.DivisibilityLocked = hasInvoiceReferences;
        vm.CodeLocked = hasInvoiceReferences;
        PopulateChainOptions(vm, existing, hasInvoiceReferences);
        return View(vm);
    }

    private void ValidateTokenUniqueness(
        FungibleTokenCatalogEntry token,
        FungibleTokenCatalogData catalog,
        FungibleTokenCatalogEntry? existing = null)
    {
        for (var index = 0; index < token.Addresses.Count; index++)
        {
            var address = token.Addresses[index];
            var codeExists = catalog.Tokens.Any(candidate =>
                candidate.Id != token.Id &&
                string.Equals(candidate.Code, token.Code, StringComparison.OrdinalIgnoreCase) &&
                candidate.Addresses.Any(other => other.ChainKey == address.ChainKey));
            if (codeExists)
                ModelState.AddModelError(nameof(FungibleTokenCatalogViewModel.Code),
                    $"A token with this currency code already exists on {chainRegistry.Find(new ChainKey(address.ChainKey))?.DisplayName ?? address.ChainKey}.");

            var contractExists = catalog.Tokens.Any(candidate =>
                candidate.Id != token.Id &&
                candidate.Addresses.Any(other =>
                    other.ChainKey == address.ChainKey &&
                    string.Equals(other.SmartContractAddress, address.SmartContractAddress, StringComparison.Ordinal)));
            if (contractExists)
                ModelState.AddModelError($"Addresses[{index}].SmartContractAddress",
                    "A token already uses this contract address on the selected chain.");

            var addressAlreadyBelongsToToken = existing?.Addresses.Any(existingAddress =>
                existingAddress.ChainKey == address.ChainKey) == true;
            if (chainRegistry.Find(new ChainKey(address.ChainKey)) is not null &&
                !addressAlreadyBelongsToToken &&
                handlers.TryGetValue(
                    FungibleTokenConfiguration.GetPaymentMethodId(address.ChainKey, token.Code),
                    out var registered) &&
                registered is not IVaultPaymentMethodHandler { VaultAsset.IsNative: false })
                ModelState.AddModelError(nameof(FungibleTokenCatalogViewModel.Code),
                    "This currency code is already registered by another payment method.");
        }

        var codeRegisteredByMultiChainPayments = catalog.Tokens.Any(candidate =>
            string.Equals(candidate.Code, token.Code, StringComparison.OrdinalIgnoreCase));
        if (!codeRegisteredByMultiChainPayments && currencies.GetCurrencyData(token.Code, false) is not null)
            ModelState.AddModelError(nameof(FungibleTokenCatalogViewModel.Code),
                "This currency code is already used by another currency.");
    }

    private void ValidateDivisibility(FungibleTokenCatalogEntry token)
    {
        foreach (var (address, index) in token.Addresses.Select((address, index) => (address, index)))
        {
            if (token.Divisibility > address.Divisibility)
                ModelState.AddModelError($"Addresses[{index}].SmartContractAddress",
                    $"Invoice divisibility cannot exceed the contract decimals on {chainRegistry.Find(new ChainKey(address.ChainKey))?.DisplayName ?? address.ChainKey}.");
        }
    }

    private async Task<bool> HasRelatedWatches(FungibleTokenCatalogEntry token)
    {
        var references = await Task.WhenAll(token.Addresses.Select(address =>
            watches.HasVaultAssetsForAsset(
                new ChainKey(address.ChainKey),
                address.SmartContractAddress,
                HttpContext.RequestAborted)));
        return references.Any(referenced => referenced);
    }

    private Task<bool> HasTokenReferences(FungibleTokenCatalogEntry token) => HasRelatedWatches(token);

    private void PreserveExistingAddresses(
        FungibleTokenCatalogEntry token,
        FungibleTokenCatalogEntry existing)
    {
        foreach (var existingAddress in existing.Addresses)
        {
            var submittedAddress = token.Addresses.FirstOrDefault(address =>
                string.Equals(address.ChainKey, existingAddress.ChainKey, StringComparison.OrdinalIgnoreCase));
            if (submittedAddress is null)
            {
                token.Addresses.Add(existingAddress);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(submittedAddress.SmartContractAddress) &&
                !string.Equals(
                    submittedAddress.SmartContractAddress,
                    existingAddress.SmartContractAddress,
                    StringComparison.Ordinal))
                ModelState.AddModelError(
                    $"Addresses[{token.Addresses.IndexOf(submittedAddress)}].SmartContractAddress",
                    "An existing contract address cannot be changed.");
            submittedAddress.SmartContractAddress = existingAddress.SmartContractAddress;
            submittedAddress.Divisibility = existingAddress.Divisibility;
        }
    }

    private void PreserveDisabledAddresses(
        FungibleTokenCatalogEntry token,
        FungibleTokenCatalogEntry existing)
    {
        foreach (var address in existing.Addresses)
        {
            if (chainRegistry.Find(new ChainKey(address.ChainKey)) is null &&
                !token.Addresses.Any(candidate => candidate.ChainKey == address.ChainKey))
                token.Addresses.Add(address);
        }
    }

    private async Task ValidateContractAddresses(
        FungibleTokenCatalogEntry token,
        FungibleTokenCatalogEntry? existing = null,
        string addressModelKey = "Addresses")
    {
        var existingAddresses = existing?.Addresses.ToDictionary(
            address => address.ChainKey,
            StringComparer.Ordinal) ?? new Dictionary<string, FungibleTokenAddressConfiguration>(StringComparer.Ordinal);
        for (var index = 0; index < token.Addresses.Count; index++)
        {
            var address = token.Addresses[index];
            if (existingAddresses.TryGetValue(address.ChainKey, out var existingAddress) &&
                string.Equals(
                    address.SmartContractAddress,
                    existingAddress.SmartContractAddress,
                    StringComparison.Ordinal))
            {
                address.Divisibility = existingAddress.Divisibility;
                continue;
            }

            var decimals = await ReadContractDivisibility(
                address.ChainKey,
                address.SmartContractAddress,
                $"{addressModelKey}[{index}].SmartContractAddress");
            if (decimals is null)
                continue;
            if (decimals is < 0 or > 77)
            {
                ModelState.AddModelError(
                    $"{addressModelKey}[{index}].SmartContractAddress",
                    "The token contract decimals value must be between 0 and 77.");
                continue;
            }
            address.Divisibility = decimals.Value;
        }
    }

    private async Task<FungibleTokenCatalogViewModel> BuildListTokensViewModel(FungibleTokenCatalogData catalog)
    {
        var warnings = tokenCatalog.LoadWarnings.ToList();
        var allWatches = new List<VaultAsset>();
        foreach (var chain in chainRegistry.Chains)
            allWatches.AddRange(await watches.GetOpenVaultAssets(chain.Key, HttpContext.RequestAborted));
        var missingTokenWatches = allWatches
            .Where(watch => !string.Equals(watch.Asset, AssetId.NativeKey, StringComparison.Ordinal))
            .GroupBy(watch => new { watch.ChainKey, Asset = watch.Asset })
            .Where(group => !catalog.Tokens.Any(token =>
                token.Addresses.Any(address =>
                    address.ChainKey == group.Key.ChainKey.Value &&
                    string.Equals(address.SmartContractAddress, group.Key.Asset, StringComparison.Ordinal))));
        warnings.AddRange(missingTokenWatches.Select(group =>
            $"{group.Count()} open watch(es) reference token contract {group.Key.Asset} on chain {group.Key.ChainKey}, which is missing from the token catalog. These watches are being skipped."));

        return new FungibleTokenCatalogViewModel
        {
            Tokens = catalog.Tokens,
            Warnings = warnings,
            // MCPL-AD-COMPONENT-BEGIN
            SponsoredTokens = await sponsorInfo.GetGlobalTokenSponsorsAsync(HttpContext.RequestAborted)
            // MCPL-AD-COMPONENT-END
        };
    }

    private async Task<int?> ReadContractDivisibility(
        string chainKey,
        string contractAddress,
        string addressModelKey)
    {
        var result = await metadataReader.ReadDivisibility(
            chainKey,
            contractAddress,
            HttpContext.RequestAborted);
        if (!result.Succeeded)
            ModelState.AddModelError(addressModelKey, result.Error!);
        return result.Divisibility;
    }

    private static FungibleTokenCatalogEntry ToCatalogEntry(FungibleTokenCatalogViewModel vm) =>
        vm.CopyTo(new FungibleTokenCatalogEntry
        {
            Divisibility = vm.Divisibility,
            Addresses = vm.Addresses.Select(address => new FungibleTokenAddressConfiguration
            {
                ChainKey = address.ChainKey ?? "",
                SmartContractAddress = address.SmartContractAddress ?? ""
            }).ToList()
        });

    private void PopulateChainOptions(
        FungibleTokenCatalogViewModel vm,
        FungibleTokenCatalogEntry? existing = null,
        bool addressesLocked = false)
    {
        var availableChains = chainRegistry.Chains.ToList();
        var submittedAddresses = vm.Addresses
            .GroupBy(address => address.ChainKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
        var existingAddresses = existing?.Addresses.ToDictionary(
            address => address.ChainKey,
            StringComparer.OrdinalIgnoreCase) ?? new Dictionary<string, FungibleTokenAddressConfiguration>(
            StringComparer.OrdinalIgnoreCase);
        vm.Addresses = availableChains.Select(chain =>
        {
            var isExisting = existingAddresses.TryGetValue(chain.Key.Value, out var existingAddress);
            submittedAddresses.TryGetValue(chain.Key.Value, out var submittedAddress);
            return new FungibleTokenAddressViewModel
            {
                ChainKey = chain.Key.Value,
                ChainDisplayName = chain.DisplayName,
                SmartContractAddress = addressesLocked && isExisting
                    ? existingAddress!.SmartContractAddress
                    : submittedAddress?.SmartContractAddress ?? existingAddress?.SmartContractAddress,
                IsLocked = addressesLocked && isExisting
            };
        }).ToList();
    }

    private void SetSavedMessage()
    {
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Success,
            Message = "Fungible token saved."
        });
        MarkRestartRequired();
    }

    private void MarkRestartRequired() => TempData[RestartRequiredTempDataKey] = true;
}

public sealed class FungibleTokenCatalogViewModel : IFungibleTokenFields
{
    public long Id { get; set; }

    [Required, StringLength(64)]
    public string Name { get; set; } = "";

    [Required, StringLength(12, MinimumLength = 2)]
    public string Code { get; set; } = "";

    [Required, StringLength(16)]
    public string Symbol { get; set; } = "";

    public string SvgIcon { get; set; } = FungibleTokenSvg.DefaultIcon;

    public string? DefaultRateRule { get; set; }
    public bool PollEveryBlock { get; set; }

    [Range(0, 77)]
    public int Divisibility { get; set; } = 8;

    public bool DivisibilityLocked { get; set; }
    public bool CodeLocked { get; set; }
    public bool RequiresRestart { get; set; }
    public List<FungibleTokenAddressViewModel> Addresses { get; set; } = [];
    public List<FungibleTokenCatalogEntry> Tokens { get; set; } = [];
    public IReadOnlyList<string> Warnings { get; set; } = [];
    // MCPL-AD-COMPONENT-BEGIN
    public SponsoredTokensPartialViewModel SponsoredTokens { get; set; } =
        new("Featured Tokens", "Discover tokens promoted by their ecosystems.", [], "Sponsored placements. Not an endorsement.");
    // MCPL-AD-COMPONENT-END
}

public sealed class FungibleTokenAddressViewModel
{
    public string? ChainKey { get; set; }
    public string? ChainDisplayName { get; set; }
    public string? SmartContractAddress { get; set; }
    public bool IsLocked { get; set; }
}
