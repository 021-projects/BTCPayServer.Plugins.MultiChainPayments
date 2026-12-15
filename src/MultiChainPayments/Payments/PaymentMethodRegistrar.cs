// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Rates;
using BTCPayServer.Plugins.Translations;
using BTCPayServer.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public sealed class TokenCurrencyDataProvider(FungibleTokenCatalog catalog) : CurrencyDataProvider
{
    public Task<CurrencyData[]> LoadCurrencyData(System.Threading.CancellationToken cancellationToken) =>
        Task.FromResult(catalog.GetTokens()
            .GroupBy(token => token.Code, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(token => token.ChainKey, StringComparer.Ordinal).First())
            .Select(token => new CurrencyData
            {
                Code = token.Code,
                Name = token.Name,
                Divisibility = token.InvoiceDivisibility,
                Symbol = token.Symbol,
                Crypto = true
            }).ToArray());
}

public static class PaymentMethodRegistrar
{
    public static void Register(IServiceCollection services, ChainRegistry chains)
    {
        var priorDescriptors = new Dictionary<Type, ServiceDescriptor>();
        services.AddSingleton<FungibleTokenCatalog>();
        services.AddSingleton<IFungibleTokenMetadataReader, FungibleTokenMetadataReader>();
        services.AddSingleton<IFungibleTokenCatalogTransferService, FungibleTokenCatalogTransferService>();
        services.AddSingleton<CurrencyDataProvider, TokenCurrencyDataProvider>();

        var nativeAssets = chains.Chains
            .Select(chain => chain.Native)
            .GroupBy(asset => asset.Code, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        foreach (var native in nativeAssets)
        {
            services.AddCurrencyData(new CurrencyData
            {
                Code = native.Code,
                Name = native.Name,
                Divisibility = native.InvoiceDivisibility,
                Symbol = native.Symbol,
                Crypto = true
            });
            var rateRules = ParseRateRules(native.DefaultRateRule);
            if (rateRules.Length > 0)
                services.AddSingleton(new DefaultRules(rateRules));
        }

        services.AddSingleton<DefaultRules>(provider =>
            new DefaultRules(provider.GetRequiredService<FungibleTokenCatalog>().GetTokens()
                .SelectMany(token => ParseRateRules(token.DefaultRateRule))
                .ToArray()));

        foreach (var chain in chains.Chains)
            services.AddDefaultPrettyName(ChainPaymentMethodIds.Native(chain), chain.DisplayName);

        services.AddSingleton<IDefaultTranslationProvider>(provider =>
            new InMemoryDefaultTranslationProvider(provider.GetRequiredService<FungibleTokenCatalog>().GetTokens()
                .Select(token => KeyValuePair.Create<string, string?>(
                    PrettyNameProvider.GetTranslationKey(FungibleTokenConfiguration.GetPaymentMethodId(token.ChainKey, token.Code)),
                    token.Name)).ToArray()));

        ComposeSingleton<PaymentMethodHandlerDictionary>(services, priorDescriptors, provider =>
        {
            var previousHandlers = ResolvePrior<PaymentMethodHandlerDictionary>(provider);
            var all = (previousHandlers?.AsEnumerable() ?? Enumerable.Empty<IPaymentMethodHandler>())
                .Concat(provider.GetServices<IPaymentMethodHandler>());
            var handlers = all.Concat(CreateAssets(provider).Select(asset => CreateHandler(provider, asset)))
                .GroupBy(handler => handler.PaymentMethodId)
                .Select(group => group.Last());
            return new PaymentMethodHandlerDictionary(handlers);
        });

        ComposeSingleton<Dictionary<PaymentMethodId, IPaymentLinkExtension>>(services, priorDescriptors, provider =>
        {
            var prior = ResolvePrior<Dictionary<PaymentMethodId, IPaymentLinkExtension>>(provider);
            var links = (prior?.Values ?? Enumerable.Empty<IPaymentLinkExtension>())
                .Concat(provider.GetServices<IPaymentLinkExtension>())
                .Concat(CreateAssets(provider).Select(asset =>
                {
                    var chain = provider.GetRequiredService<ChainRegistry>().Get(asset.ChainKey);
                    return (IPaymentLinkExtension)new VaultPaymentLinkExtension(
                        chain,
                        asset,
                        provider.GetRequiredService<ChainFamilyRegistry>().Get(chain).Links);
                }))
                .GroupBy(extension => extension.PaymentMethodId)
                .Select(group => group.Last())
                .ToDictionary(extension => extension.PaymentMethodId);
            return links;
        });

        ComposeSingleton<Dictionary<PaymentMethodId, ICheckoutModelExtension>>(services, priorDescriptors, provider =>
        {
            var prior = ResolvePrior<Dictionary<PaymentMethodId, ICheckoutModelExtension>>(provider);
            var links = provider.GetRequiredService<Dictionary<PaymentMethodId, IPaymentLinkExtension>>();
            var extensions = (prior?.Values ?? Enumerable.Empty<ICheckoutModelExtension>())
                .Concat(provider.GetServices<ICheckoutModelExtension>())
                .Concat(CreateAssets(provider).Select(asset =>
                {
                    return (ICheckoutModelExtension)new VaultCheckoutModelExtension(
                        asset, links[new PaymentMethodId(asset.PaymentMethodId)]);
                }))
                .GroupBy(extension => extension.PaymentMethodId)
                .Select(group => group.Last())
                .ToDictionary(extension => extension.PaymentMethodId);
            return extensions;
        });

        ComposeSingleton<TransactionLinkProviders>(services, priorDescriptors, provider =>
        {
            var prior = ResolvePrior<TransactionLinkProviders>(provider);
            var entries = provider.GetServices<TransactionLinkProviders.Entry>()
                .Concat(prior?.Select(pair => new TransactionLinkProviders.Entry(pair.Key, pair.Value)) ??
                        Enumerable.Empty<TransactionLinkProviders.Entry>())
                .Concat(CreateAssets(provider).Select(asset =>
                {
                    var chain = provider.GetRequiredService<ChainRegistry>().Get(asset.ChainKey);
                    var family = provider.GetRequiredService<ChainFamilyRegistry>().Get(chain);
                    return new TransactionLinkProviders.Entry(
                        new PaymentMethodId(asset.PaymentMethodId),
                        new ChainTransactionLinkProvider(
                            provider.GetRequiredService<ChainOptionsRegistry>().Get(chain).BlockExplorerTxUrl,
                            family.TxHashes));
                }))
                .GroupBy(entry => entry.PaymentMethodId)
                .Select(group => group.Last());
            return new TransactionLinkProviders(entries, provider.GetRequiredService<SettingsRepository>());
        });

        ComposeSingleton<PrettyNameProvider>(services, priorDescriptors, provider =>
        {
            var prior = ResolvePrior<PrettyNameProvider>(provider);
            var handlers = provider.GetServices<IPaymentMethodHandler>()
                .Concat(ResolvePrior<PaymentMethodHandlerDictionary>(provider)?.AsEnumerable() ??
                        Enumerable.Empty<IPaymentMethodHandler>());
            var priorNames = handlers
                .Select(handler => (handler.PaymentMethodId, Name: prior?.PrettyName(handler.PaymentMethodId, true)))
                .Where(item => !string.IsNullOrEmpty(item.Name) &&
                               item.Name != item.PaymentMethodId.ToString())
                .Select(item => new PrettyNameProvider.UntranslatedPrettyName(item.PaymentMethodId, item.Name!));
            var catalogNames = CreateAssets(provider)
                .Select(asset => new PrettyNameProvider.UntranslatedPrettyName(
                    new PaymentMethodId(asset.PaymentMethodId), asset.Name));
            var registeredNames = provider.GetServices<PrettyNameProvider.UntranslatedPrettyName>();
            return new PrettyNameProvider(
                registeredNames.Concat(priorNames).Concat(catalogNames),
                provider.GetRequiredService<IStringLocalizer>());
        });
    }

    private static IReadOnlyList<AssetDescriptor> CreateAssets(IServiceProvider provider)
    {
        var chains = provider.GetRequiredService<ChainRegistry>();
        var catalog = provider.GetRequiredService<IAssetCatalog>();
        var tokens = provider.GetRequiredService<FungibleTokenCatalog>();
        var assets = new List<AssetDescriptor>();
        foreach (var chain in chains.Chains)
        {
            var native = catalog.Find(chain.Key, AssetId.Native);
            if (native is not null)
                assets.Add(native);
            var addresses = provider.GetRequiredService<ChainFamilyRegistry>().Get(chain).Addresses;
            foreach (var token in tokens.GetTokens().Where(token => token.ChainKey == chain.Key.Value))
            {
                var descriptor = catalog.Find(chain.Key, token.GetAsset(addresses));
                if (descriptor is not null)
                    assets.Add(descriptor);
            }
        }
        return assets;
    }

    private static string[] ParseRateRules(string? rateRule) =>
        rateRule?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];

    private static VaultPaymentMethodHandler CreateHandler(IServiceProvider provider, AssetDescriptor asset) =>
        new(
            provider.GetRequiredService<ChainRegistry>().Get(asset.ChainKey),
            asset,
            provider.GetRequiredService<IAddressAllocator>(),
            provider.GetRequiredService<IChainConfigValidator>(),
            provider.GetRequiredService<IChainStoreSettings>(),
            provider.GetRequiredService<ChainFamilyRegistry>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<VaultPaymentMethodHandler>>());

    private static void ComposeSingleton<TService>(
        IServiceCollection services,
        Dictionary<Type, ServiceDescriptor> priorDescriptors,
        Func<IServiceProvider, TService> factory)
        where TService : class
    {
        var previous = services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(TService));
        if (previous is not null)
            priorDescriptors[typeof(TService)] = previous;
        services.RemoveAll<TService>();
        services.AddSingleton<TService>(provider =>
        {
            var registered = _priorDescriptors.GetValue(
                provider, _ => new ConcurrentDictionary<Type, ServiceDescriptor>());
            foreach (var (serviceType, descriptor) in priorDescriptors)
                registered.TryAdd(serviceType, descriptor);
            return factory(provider);
        });
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IServiceProvider, ConcurrentDictionary<Type, ServiceDescriptor>> _priorDescriptors = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IServiceProvider, ConcurrentDictionary<Type, Lazy<object?>>> _priorInstances = new();

    private static TService? ResolvePrior<TService>(IServiceProvider provider) where TService : class
    {
        if (!_priorDescriptors.TryGetValue(provider, out var descriptors) ||
            !descriptors.TryGetValue(typeof(TService), out var descriptor))
            return null;

        var instances = _priorInstances.GetValue(
            provider, _ => new ConcurrentDictionary<Type, Lazy<object?>>());
        var instance = instances.GetOrAdd(typeof(TService), _ => new Lazy<object?>(() =>
        {
            if (descriptor.ImplementationInstance is { } value)
                return value;
            if (descriptor.ImplementationFactory is { } factory)
                return factory(provider);
            return descriptor.ImplementationType is { } implementationType
                ? ActivatorUtilities.CreateInstance(provider, implementationType)
                : null;
        }, LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        return instance as TService;
    }
}
