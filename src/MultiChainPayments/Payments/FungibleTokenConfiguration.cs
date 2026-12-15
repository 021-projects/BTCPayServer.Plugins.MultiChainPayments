// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using BTCPayServer.Plugins.MultiChainPayments;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.MultiChainPayments.Payments;

public sealed class FungibleTokenConfiguration : IFungibleTokenFields
{
    public required string ChainKey { get; set; }

    public string SmartContractAddress { get; set; } = "";
    public string Name { get; set; } = "";
    public string Code { get; set; } = "";
    public string Symbol { get; set; } = "";
    public string SvgIcon { get; set; } = FungibleTokenSvg.DefaultIcon;
    public int Divisibility { get; set; }
    public int InvoiceDivisibility { get; set; }
    public string? DefaultRateRule { get; set; }
    public bool PollEveryBlock { get; set; }

    public static PaymentMethodId GetPaymentMethodId(string chainKey, string code) =>
        GetPaymentMethodId(new ChainKey(chainKey), code);

    public static PaymentMethodId GetPaymentMethodId(ChainKey chainKey, string code) =>
        new($"{code}-{chainKey.Value.ToUpperInvariant()}");

    public AssetId GetAsset(IAddressCodec addresses) => AssetId.FungibleToken(SmartContractAddress, addresses);
}

public sealed class FungibleTokenStoreConfiguration
{
    public bool Enabled { get; set; }
}

public sealed class FungibleTokenCatalogData
{
    public List<FungibleTokenCatalogEntry> Tokens { get; set; } = [];
}

public sealed class FungibleTokenCatalogEntry : IFungibleTokenFields
{
    [Newtonsoft.Json.JsonIgnore]
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Code { get; set; } = "";
    public string Symbol { get; set; } = "";
    public string SvgIcon { get; set; } = FungibleTokenSvg.DefaultIcon;
    public int Divisibility { get; set; }
    public string? DefaultRateRule { get; set; }
    public bool PollEveryBlock { get; set; }
    public List<FungibleTokenAddressConfiguration> Addresses { get; set; } = [];
}

public sealed class FungibleTokenAddressConfiguration
{
    public string ChainKey { get; set; } = "";
    public string SmartContractAddress { get; set; } = "";
    public int Divisibility { get; set; }
}

public sealed class FungibleTokenCatalog(
    IFungibleTokenStore tokenStore,
    ChainRegistry chainRegistry,
    ILogger<FungibleTokenCatalog> logger)
{
    private readonly object _lock = new();
    private FungibleTokenConfiguration[]? _tokens;
    private string[] _loadWarnings = [];

    public FungibleTokenConfiguration[] GetTokens()
    {
        lock (_lock)
        {
            if (_tokens is not null)
                return _tokens;
        }

        return Load().GetAwaiter().GetResult().Tokens
            .SelectMany(FlattenEnabled)
            .ToArray();
    }

    public AssetId[] AllAssets => GetTokens()
        .Select(token => token.GetAsset(ChainAddressCodecs.Get(
            chainRegistry.Get(new ChainKey(token.ChainKey)).Family)))
        .ToArray();

    public async Task<FungibleTokenCatalogData> Load()
    {
        var storedTokens = await tokenStore.GetAll();
        var tokens = new List<FungibleTokenCatalogEntry>();
        var runtimeTokens = new List<FungibleTokenConfiguration>();
        var codes = new HashSet<(string ChainKey, string Code)>();
        var contracts = new HashSet<(string ChainKey, string Contract)>();
        var warnings = new List<string>();
        foreach (var (storedToken, index) in storedTokens.Select((token, index) => (token, index)))
        {
            var entry = FromEntity(storedToken);
            foreach (var chainMeta in storedToken.ChainMeta)
            {
                var chain = chainRegistry.Find(chainMeta.ChainKey);
                if (chain is null)
                {
                    entry.Addresses.Add(new FungibleTokenAddressConfiguration
                    {
                        ChainKey = chainMeta.ChainKey.Value,
                        SmartContractAddress = chainMeta.SmartContractAddress,
                        Divisibility = chainMeta.Divisibility
                    });
                    continue;
                }

                var token = FromEntity(storedToken, chain.Key.Value, chainMeta);
                if (!TryNormalize(token, chainRegistry, out var error))
                {
                    AddLoadWarning(warnings, index, error!);
                    continue;
                }
                if (codes.Contains((token.ChainKey, token.Code)))
                {
                    AddLoadWarning(warnings, index, "duplicate currency code");
                    continue;
                }
                if (contracts.Contains((token.ChainKey, token.SmartContractAddress)))
                {
                    AddLoadWarning(warnings, index, "duplicate contract address");
                    continue;
                }

                codes.Add((token.ChainKey, token.Code));
                contracts.Add((token.ChainKey, token.SmartContractAddress));
                runtimeTokens.Add(token);
                token.CopyTo(entry);
                entry.Addresses.Add(new FungibleTokenAddressConfiguration
                {
                    ChainKey = token.ChainKey,
                    SmartContractAddress = token.SmartContractAddress,
                    Divisibility = token.Divisibility
                });
            }

            if (entry.Addresses.Count > 0)
                tokens.Add(entry);
            else if (storedToken.ChainMeta.Count == 0)
                AddLoadWarning(warnings, index, "no valid chain addresses");
        }

        var loaded = new FungibleTokenCatalogData { Tokens = tokens };
        lock (_lock)
        {
            _tokens = runtimeTokens.ToArray();
            _loadWarnings = warnings.ToArray();
        }
        return loaded;
    }

    public async Task Save(FungibleTokenCatalogData catalog)
    {
        var storedTokens = catalog.Tokens.Select(ToEntity).ToArray();
        await tokenStore.ReplaceAll(storedTokens);
        lock (_lock)
        {
            _tokens = catalog.Tokens.SelectMany(FlattenEnabled).ToArray();
            _loadWarnings = [];
        }
    }

    private FungibleToken ToEntity(FungibleTokenCatalogEntry token)
    {
        var entity = token.CopyTo(new FungibleToken
        {
            Id = token.Id,
            Divisibility = token.Divisibility
        });
        foreach (var address in token.Addresses)
        {
            entity.ChainMeta.Add(new FungibleTokenChainMeta
            {
                FungibleTokenId = token.Id,
                ChainKey = new ChainKey(address.ChainKey),
                SmartContractAddress = address.SmartContractAddress,
                Divisibility = address.Divisibility
            });
        }

        return entity;
    }

    private static FungibleTokenCatalogEntry FromEntity(FungibleToken token) =>
        token.CopyTo(new FungibleTokenCatalogEntry
        {
            Id = token.Id,
            Divisibility = token.Divisibility
        });

    private static FungibleTokenConfiguration FromEntity(
        FungibleToken token,
        string chainKey,
        FungibleTokenChainMeta chainMeta)
    {
        return token.CopyTo(new FungibleTokenConfiguration
        {
            ChainKey = chainKey,
            SmartContractAddress = chainMeta.SmartContractAddress,
            Divisibility = chainMeta.Divisibility,
            InvoiceDivisibility = token.Divisibility
        });
    }

    private IEnumerable<FungibleTokenConfiguration> FlattenEnabled(FungibleTokenCatalogEntry token) =>
        token.Addresses
            .Where(address => chainRegistry.Find(new ChainKey(address.ChainKey)) is not null)
            .Select(address => token.CopyTo(new FungibleTokenConfiguration
            {
                ChainKey = address.ChainKey,
                SmartContractAddress = address.SmartContractAddress,
                Divisibility = address.Divisibility,
                InvoiceDivisibility = token.Divisibility
            }));

    private void AddLoadWarning(List<string> warnings, int index, string reason)
    {
        warnings.Add($"Fungible token catalog entry {index + 1} was skipped: {reason}");
        logger.LogWarning("Skipping fungible token catalog entry {Entry}: {Reason}", index + 1, reason);
    }

    public string[] LoadWarnings
    {
        get
        {
            lock (_lock)
                return _loadWarnings.ToArray();
        }
    }

    public FungibleTokenConfiguration? FindByAsset(ChainKey chainKey, string assetKey) =>
        GetTokens().FirstOrDefault(t => string.Equals(t.ChainKey, chainKey.Value, StringComparison.Ordinal) &&
            string.Equals(t.SmartContractAddress, assetKey, StringComparison.Ordinal));

    public static bool TryNormalize(
        FungibleTokenCatalogEntry? token,
        ChainRegistry chainRegistry,
        out string? error)
    {
        error = null;
        if (token is null)
        {
            error = "Token entry is missing.";
            return false;
        }
        if (token.Addresses is null)
        {
            error = "Token addresses are missing.";
            return false;
        }

        var normalizedAddresses = new List<FungibleTokenAddressConfiguration>();
        var chains = new HashSet<string>(StringComparer.Ordinal);
        foreach (var address in token.Addresses)
        {
            if (string.IsNullOrWhiteSpace(address.SmartContractAddress))
                continue;

            ChainKey chainKey;
            try
            {
                chainKey = new ChainKey(address.ChainKey.Trim());
            }
            catch (ArgumentException)
            {
                error = "The selected chain key is invalid.";
                return false;
            }

            var chain = chainRegistry.Find(chainKey) ??
                        BuiltInChains.All.FirstOrDefault(candidate => candidate.Key == chainKey);
            if (chain is null)
            {
                error = $"Chain '{chainKey.Value}' is not supported.";
                return false;
            }
            var configuration = token.CopyTo(new FungibleTokenConfiguration
            {
                ChainKey = chainKey.Value,
                SmartContractAddress = address.SmartContractAddress,
                Divisibility = address.Divisibility,
                InvoiceDivisibility = token.Divisibility
            });
            if (!TryNormalize(configuration, chain, out error))
                return false;
            if (!chains.Add(configuration.ChainKey))
            {
                error = $"Only one contract address can be configured for chain '{configuration.ChainKey}'.";
                return false;
            }

            normalizedAddresses.Add(new FungibleTokenAddressConfiguration
            {
                ChainKey = configuration.ChainKey,
                SmartContractAddress = configuration.SmartContractAddress,
                Divisibility = configuration.Divisibility
            });
            token.Name = configuration.Name;
            token.Code = configuration.Code;
            token.Symbol = configuration.Symbol;
            token.SvgIcon = configuration.SvgIcon;
        }

        if (normalizedAddresses.Count == 0)
        {
            error = "At least one fungible-token contract address is required.";
            return false;
        }

        token.Addresses = normalizedAddresses;
        return true;
    }

    public static bool TryNormalize(FungibleTokenConfiguration? token, ChainRegistry chainRegistry, out string? error)
    {
        error = null;
        if (token is null)
        {
            error = "Token entry is missing.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(token.ChainKey))
        {
            error = "A chain must be selected.";
            return false;
        }
        ChainKey chainKey;
        try
        {
            chainKey = new ChainKey(token.ChainKey.Trim());
            token.ChainKey = chainKey.Value;
        }
        catch (ArgumentException)
        {
            error = "The selected chain key is invalid.";
            return false;
        }

        var chain = chainRegistry.Find(chainKey);
        if (chain is null)
        {
            error = $"Chain '{token.ChainKey}' is not enabled.";
            return false;
        }
        return TryNormalize(token, chain, out error);
    }

    private static bool TryNormalize(
        FungibleTokenConfiguration token,
        ChainDescriptor chain,
        out string? error)
    {
        error = null;
        var addresses = ChainAddressCodecs.Get(chain.Family);
        if (token.SmartContractAddress is null || token.Name is null ||
            token.Code is null || token.Symbol is null)
        {
            error = "Token fields cannot be missing.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(token.SvgIcon))
            token.SvgIcon = FungibleTokenSvg.DefaultIcon;
        if (!addresses.TryParse(token.SmartContractAddress, out var address, out error))
            return false;
        if (addresses.IsZero(address))
        {
            error = "The zero address cannot be used as a fungible token contract.";
            return false;
        }
        token.SmartContractAddress = address;
        token.Name = token.Name.Trim();
        token.Code = token.Code.Trim().ToUpperInvariant();
        token.Symbol = token.Symbol.Trim();
        if (token.Name.Length is 0 or > 64)
        {
            error = "Token name must contain between 1 and 64 characters.";
            return false;
        }
        if (token.Code.Length is < 1 or > 12 || token.Code.Any(c => !char.IsAsciiLetterOrDigit(c)))
        {
            error = "Code must contain only 1 to 12 letters or digits.";
            return false;
        }
        if (token.Code == chain.Native.Code)
        {
            error = $"Token code {token.Code} is reserved for the native asset on this chain.";
            return false;
        }
        if (token.Symbol.Length is 0 or > 16)
        {
            error = "Token symbol must contain between 1 and 16 characters.";
            return false;
        }
        if (token.InvoiceDivisibility is < 0 or > 77)
        {
            error = "Invoice divisibility must be between 0 and 18.";
            return false;
        }
        if (token.Divisibility is < 0 or > 77)
        {
            error = "Chain divisibility must be between 0 and 77.";
            return false;
        }
        if (!FungibleTokenSvg.TryValidate(token.SvgIcon, out var svg, out error))
            return false;
        token.SvgIcon = svg;
        return true;
    }
}

public sealed class BtcPayAssetCatalog(ChainRegistry chains, FungibleTokenCatalog tokens) : IAssetCatalog
{
    public AssetDescriptor? Find(ChainKey chainKey, AssetId asset)
    {
        var chain = chains.Get(chainKey);
        if (asset.IsNative)
        {
            var native = chain.Native;
            return new AssetDescriptor(
                chainKey,
                asset,
                native.Code,
                native.Name,
                native.Symbol,
                chain.PaymentMethodIdFor(native.Code),
                native.InvoiceDivisibility,
                native.Decimals,
                native.LogoDataUri,
                true);
        }

        var token = tokens.FindByAsset(chainKey, asset.Key);
        return token is null
            ? null
            : new AssetDescriptor(
                chainKey,
                asset,
                token.Code,
                token.Name,
                token.Symbol,
                chain.PaymentMethodIdFor(token.Code),
                token.InvoiceDivisibility,
                token.Divisibility,
                token.SvgIcon,
                token.PollEveryBlock);
    }
}

public static class FungibleTokenSvg
{
    public const string DefaultIcon = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 512 512"><path fill="#f0c419" d="M256 512C114.847 512 0 397.153 0 256S114.847 0 256 0s256 114.847 256 256-114.847 256-256 256"/><path fill="#b5901a" d="M256 0c-2.966 0-5.888.124-8.828.221v43.917c0 4.882 3.946 8.828 8.828 8.828s8.828-3.946 8.828-8.828V.221C261.888.124 258.966 0 256 0m174.543 68.974-30.711 30.711a8.83 8.83 0 0 0 0 12.491 8.8 8.8 0 0 0 6.241 2.586 8.83 8.83 0 0 0 6.241-2.586l30.711-30.72a261 261 0 0 0-12.482-12.482M459.034 256a8.82 8.82 0 0 0 8.828 8.828h43.917c.097-2.94.221-5.87.221-8.828s-.124-5.888-.221-8.828h-43.917a8.82 8.82 0 0 0-8.828 8.828M412.31 399.828c-3.452-3.452-9.031-3.452-12.482 0s-3.452 9.031 0 12.482l30.711 30.72a256 256 0 0 0 12.482-12.491zM256 459.034a8.82 8.82 0 0 0-8.828 8.828v43.917c2.94.097 5.862.221 8.828.221s5.888-.124 8.828-.221v-43.917a8.82 8.82 0 0 0-8.828-8.828M99.69 399.828l-30.711 30.711a256 256 0 0 0 12.482 12.491l30.711-30.72c3.452-3.452 3.452-9.031 0-12.482s-9.03-3.452-12.482 0m-99.466-135h43.917c4.873 0 8.828-3.946 8.828-8.828s-3.955-8.828-8.828-8.828H.224c-.106 2.94-.221 5.87-.221 8.828.001 2.957.115 5.888.221 8.828m68.75-183.371 30.711 30.711a8.8 8.8 0 0 0 6.25 2.586 8.8 8.8 0 0 0 6.241-2.586c3.443-3.443 3.443-9.031 0-12.482l-30.72-30.711a261 261 0 0 0-12.482 12.482"/><path fill="#b5901a" d="M467.862 256c0-117.01-94.852-211.862-211.862-211.862S44.138 138.99 44.138 256 138.99 467.862 256 467.862 467.862 373.01 467.862 256"/><path fill="#7f6012" d="M256 105.931c-82.75 0-150.069 67.319-150.069 150.069S173.25 406.069 256 406.069 406.069 338.75 406.069 256 338.75 105.931 256 105.931m0 317.793c-92.487 0-167.724-75.237-167.724-167.724S163.513 88.276 256 88.276 423.724 163.513 423.724 256 348.487 423.724 256 423.724"/><path fill="#7f6012" d="M256 105.931c-29.846 0-61.793 60.301-61.793 150.069S226.154 406.069 256 406.069 317.793 345.768 317.793 256 285.846 105.931 256 105.931m0 317.793c-44.553 0-79.448-73.675-79.448-167.724S211.447 88.276 256 88.276 335.448 161.951 335.448 256 300.553 423.724 256 423.724"/><path fill="#7f6012" d="M97.103 264.828h326.621v-17.656H97.103z"/><path fill="#7f6012" d="M247.172 414.897h17.656V97.103h-17.656z"/></svg>""";
    private const int MaxLength = 8_388_608; // ~8 MB
    public static bool TryValidate(string? input, out string validated, out string? error)
    {
        validated = "";
        error = null;
        if (string.IsNullOrWhiteSpace(input) || input.Length > MaxLength)
        {
            error = $"SVG icon is required and must be at most {MaxLength} characters.";
            return false;
        }

        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxLength
            };

            using var stringReader = new StringReader(input);
            using var reader = XmlReader.Create(stringReader, settings);
            var document = System.Xml.Linq.XDocument.Load(reader);
            XNamespace svgNamespace = "http://www.w3.org/2000/svg";
            if (document.Root?.Name != svgNamespace + "svg")
            {
                error = "SVG icon must have an SVG root element.";
                return false;
            }

            validated = input;
            return true;
        }
        catch (XmlException)
        {
            error = "SVG icon is not valid XML.";
            return false;
        }
    }
}
