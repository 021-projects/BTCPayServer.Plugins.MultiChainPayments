// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.MultiChainPayments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Rates;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public interface IFungibleTokenCatalogTransferService
{
    string ExportJson(IEnumerable<FungibleTokenCatalogEntry> tokens);
    Task<FungibleTokenImportResult> ImportJsonAsync(string json, CancellationToken cancellationToken = default);
}

public sealed record FungibleTokenImportResult(
    bool Succeeded,
    int ImportedCount,
    IReadOnlyList<string> Errors);

public sealed class FungibleTokenTransferEntry : IFungibleTokenFields
{
    public string Name { get; set; } = "";
    public string Code { get; set; } = "";
    public string Symbol { get; set; } = "";
    public string SvgIcon { get; set; } = FungibleTokenSvg.DefaultIcon;
    public int Divisibility { get; set; }
    public string? DefaultRateRule { get; set; }
    public bool PollEveryBlock { get; set; }
    public List<FungibleTokenTransferAddress> Addresses { get; set; } = [];
}

public sealed class FungibleTokenTransferAddress
{
    public string ChainKey { get; set; } = "";
    public string SmartContractAddress { get; set; } = "";
    public int Divisibility { get; set; }
}

public sealed class FungibleTokenCatalogTransferService(
    FungibleTokenCatalog tokenCatalog,
    ChainRegistry chainRegistry,
    PaymentMethodHandlerDictionary handlers,
    CurrencyNameTable currencies,
    IFungibleTokenMetadataReader metadataReader) : IFungibleTokenCatalogTransferService
{
    public string ExportJson(IEnumerable<FungibleTokenCatalogEntry> tokens) =>
        JsonConvert.SerializeObject(tokens.Select(token =>
        {
            var transfer = token.CopyTo(new FungibleTokenTransferEntry
            {
                Divisibility = token.Divisibility,
                Addresses = token.Addresses.Select(address => new FungibleTokenTransferAddress
                {
                    ChainKey = address.ChainKey,
                    SmartContractAddress = address.SmartContractAddress,
                    Divisibility = address.Divisibility
                }).ToList()
            });
            return transfer;
        }), Formatting.Indented);

    public async Task<FungibleTokenImportResult> ImportJsonAsync(
        string json,
        CancellationToken cancellationToken = default)
    {
        JArray array;
        try
        {
            array = JArray.Parse(json);
        }
        catch (JsonException)
        {
            return Failure("The uploaded file is not valid token catalog JSON.");
        }

        var imported = new List<FungibleTokenCatalogEntry?>();
        for (var index = 0; index < array.Count; index++)
        {
            if (array[index] is not JObject item)
                return Failure($"Token entry {index + 1} must be a JSON object.");

            var properties = item.Properties().ToDictionary(property => property.Name, StringComparer.OrdinalIgnoreCase);
            var requiredProperties = new[]
            {
                nameof(FungibleTokenTransferEntry.Addresses),
                nameof(FungibleTokenTransferEntry.Name),
                nameof(FungibleTokenTransferEntry.Code),
                nameof(FungibleTokenTransferEntry.Symbol),
                nameof(FungibleTokenTransferEntry.Divisibility)
            };
            if (requiredProperties.Any(name => !properties.ContainsKey(name)))
                return Failure($"Token entry {index + 1} is missing one or more required properties.");

            if (requiredProperties.Any(name => properties[name].Value.Type == JTokenType.Null))
                return Failure($"Token entry {index + 1} has null values for one or more required properties.");
            if (properties[nameof(FungibleTokenTransferEntry.Addresses)].Value is not JArray addresses ||
                addresses.Any(address => address is not JObject))
                return Failure($"Token entry {index + 1} contains invalid chain address metadata.");

            try
            {
                var transfer = item.ToObject<FungibleTokenTransferEntry>();
                if (transfer is null)
                    return Failure($"Token entry {index + 1} contains invalid data.");

                var token = transfer.CopyTo(new FungibleTokenCatalogEntry
                {
                    Divisibility = transfer.Divisibility
                });
                foreach (var address in transfer.Addresses)
                {
                    ChainKey chainKey;
                    try
                    {
                        chainKey = new ChainKey(address.ChainKey);
                    }
                    catch (ArgumentException)
                    {
                        return Failure($"Token entry {index + 1} references unsupported chain key {address.ChainKey}.");
                    }
                    if (!BuiltInChains.All.Any(chain => chain.Key == chainKey))
                        return Failure($"Token entry {index + 1} references unsupported chain key {address.ChainKey}.");

                    token.Addresses.Add(new FungibleTokenAddressConfiguration
                    {
                        ChainKey = chainKey.Value,
                        SmartContractAddress = address.SmartContractAddress,
                        Divisibility = address.Divisibility
                    });
                }
                imported.Add(token);
            }
            catch (JsonException)
            {
                return Failure($"Token entry {index + 1} contains a property with an invalid value.");
            }
        }

        if (imported.Count == 0)
            return Failure("The JSON file does not contain any tokens.");

        var catalog = await tokenCatalog.Load();
        var errors = new List<string>();
        var additions = new List<FungibleTokenCatalogEntry>();
        var existingCodes = catalog.Tokens
            .SelectMany(token => token.Addresses.Select(address => (address.ChainKey, token.Code)))
            .ToHashSet();
        var existingContracts = catalog.Tokens
            .SelectMany(token => token.Addresses.Select(address =>
                (address.ChainKey, address.SmartContractAddress)))
            .ToHashSet();
        var catalogCodes = catalog.Tokens
            .Select(token => token.Code)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (token, index) in imported.Select((token, index) => (token, index)))
        {
            if (token is null)
            {
                errors.Add($"Token entry {index + 1} is missing.");
                continue;
            }

            token.Id = 0;
            foreach (var address in token.Addresses)
            {
                if (chainRegistry.Find(new ChainKey(address.ChainKey)) is not null)
                    address.Divisibility = 0;
            }
            if (!FungibleTokenCatalog.TryNormalize(token, chainRegistry, out var error))
            {
                errors.Add($"Token entry {index + 1}: {error}");
                continue;
            }

            var metadataValid = true;
            foreach (var address in token.Addresses)
            {
                if (chainRegistry.Find(new ChainKey(address.ChainKey)) is null)
                {
                    if (address.Divisibility is < 0 or > 77 ||
                        token.Divisibility > address.Divisibility)
                    {
                        errors.Add($"Token entry {index + 1}: invalid chain divisibility on {address.ChainKey}.");
                        metadataValid = false;
                        break;
                    }
                    continue;
                }

                var metadata = await metadataReader.ReadDivisibility(
                    address.ChainKey,
                    address.SmartContractAddress,
                    cancellationToken);
                if (!metadata.Succeeded)
                {
                    errors.Add($"Token entry {index + 1}: {metadata.Error}");
                    metadataValid = false;
                    break;
                }

                address.Divisibility = metadata.Divisibility!.Value;
                if (token.Divisibility > address.Divisibility)
                {
                    errors.Add($"Token entry {index + 1}: invoice divisibility cannot exceed the contract decimals on {address.ChainKey}.");
                    metadataValid = false;
                    break;
                }
            }
            if (!metadataValid)
                continue;

            var duplicateCode = token.Addresses.Any(address =>
                existingCodes.Contains((address.ChainKey, token.Code)));
            var duplicateContract = token.Addresses.Any(address =>
                existingContracts.Contains((address.ChainKey, address.SmartContractAddress)));
            if (duplicateCode || duplicateContract)
            {
                errors.Add($"Token entry {index + 1}: a token with this code or contract already exists on one of the selected chains.");
                continue;
            }

            if (token.Addresses.Any(address =>
                    handlers.TryGetValue(
                        FungibleTokenConfiguration.GetPaymentMethodId(address.ChainKey, token.Code),
                        out var registered) &&
                    registered is not IVaultPaymentMethodHandler { VaultAsset.IsNative: false }))
            {
                errors.Add($"Token entry {index + 1}: this currency code is already registered by another payment method.");
                continue;
            }

            if (!catalogCodes.Contains(token.Code) && currencies.GetCurrencyData(token.Code, false) is not null)
            {
                errors.Add($"Token entry {index + 1}: this currency code is already used by another currency.");
                continue;
            }

            additions.Add(token);
            foreach (var address in token.Addresses)
            {
                existingCodes.Add((address.ChainKey, token.Code));
                existingContracts.Add((address.ChainKey, address.SmartContractAddress));
            }
            catalogCodes.Add(token.Code);
        }

        if (errors.Count > 0)
            return new FungibleTokenImportResult(false, 0, errors);

        catalog.Tokens.AddRange(additions);
        await tokenCatalog.Save(catalog);
        return new FungibleTokenImportResult(true, additions.Count, []);
    }

    private static FungibleTokenImportResult Failure(string error) =>
        new(false, 0, [error]);
}
