using BTCPayServer;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Tvm;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MultiChainPayments.Tests.TestDoubles;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class PaymentMethodRegistrarTests
{
    [Fact]
    public void RegistersNativeAndCatalogTokenHandlersLinksAndCheckoutExtensions()
    {
        var chain = BuiltInChains.Ethereum;
        var registry = ChainRegistry.From(new ConfigurationBuilder().Build());
        var token = new FungibleTokenConfiguration
        {
            ChainKey = chain.Key.Value,
            SmartContractAddress = "0x3333333333333333333333333333333333333333",
            Name = "Test Token",
            Code = "TST",
            Symbol = "T",
            SvgIcon = "<svg xmlns='http://www.w3.org/2000/svg'><path d='M0 0'/></svg>",
            Divisibility = 18,
            InvoiceDivisibility = 6,
            DefaultRateRule = "TST_USD = kraken(TST_USD)\nTST_BTC = kraken(TST_BTC)"
        };
        var native = NativeAssetDescriptor(chain);
        var tokenAsset = new AssetDescriptor(
            chain.Key,
            token.GetAsset(EvmAddressCodec.Instance),
            token.Code,
            token.Name,
            token.Symbol,
            FungibleTokenConfiguration.GetPaymentMethodId(chain.Key, token.Code).ToString(),
            token.InvoiceDivisibility,
            token.Divisibility,
            null);
        var settings = new FakeSettingsRepository();
        var tokenStore = new FakeFungibleTokenStore(
        [
            new FungibleToken
            {
                Name = token.Name,
                Code = token.Code,
                Symbol = token.Symbol,
                SvgIcon = token.SvgIcon,
                Divisibility = token.InvoiceDivisibility,
                DefaultRateRule = token.DefaultRateRule,
                ChainMeta =
                [
                    new FungibleTokenChainMeta
                    {
                        ChainKey = new ChainKey("ethereum"),
                        SmartContractAddress = token.SmartContractAddress,
                        Divisibility = token.Divisibility
                    }
                ]
            }
        ]);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BTCPAY_MCPAY_ETHEREUM_FACTORY"] = "0x2222222222222222222222222222222222222222",
            ["BTCPAY_MCPAY_ETHEREUM_INIT_CODE_HASH"] =
                "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(registry);
        var tokenCatalog = new FungibleTokenCatalog(
            tokenStore, registry, NullLogger<FungibleTokenCatalog>.Instance);
        services.AddSingleton(new ChainFamilyRegistry(
        [
            new SimulatedEvmFamily(new ChainSimulator()),
            new TvmFamily(
                new UnusedEndpointFactory(),
                tokenCatalog,
                new ChainOptionsRegistry([ChainOptions.From(configuration, BuiltInChains.Tron)]))
        ]));
        services.AddSingleton(new ChainOptionsRegistry([ChainOptions.From(configuration, chain)]));
        services.AddSingleton<ISettingsRepository>(settings);
        services.AddSingleton<IFungibleTokenStore>(tokenStore);
        services.AddSingleton<IAddressAllocator>(new UnusedAllocator());
        services.AddSingleton<IChainConfigValidator>(new UnusedValidator());
        services.AddSingleton<IChainStoreSettings>(new UnusedStoreSettings());
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton<IAssetCatalog>(new TestAssetCatalog([native, tokenAsset]));

        PaymentMethodRegistrar.Register(services, registry);
        using var provider = services.BuildServiceProvider();

        var nativeId = new PaymentMethodId(native.PaymentMethodId);
        var tokenId = new PaymentMethodId(tokenAsset.PaymentMethodId);
        var handlers = provider.GetRequiredService<PaymentMethodHandlerDictionary>();
        var links = provider.GetRequiredService<Dictionary<PaymentMethodId, IPaymentLinkExtension>>();
        var checkout = provider.GetRequiredService<Dictionary<PaymentMethodId, ICheckoutModelExtension>>();

        Assert.True(handlers.TryGetValue(nativeId, out _));
        Assert.True(handlers.TryGetValue(tokenId, out _));
        Assert.Contains(nativeId, links.Keys);
        Assert.Contains(tokenId, links.Keys);
        Assert.Contains(nativeId, checkout.Keys);
        Assert.Contains(tokenId, checkout.Keys);
        Assert.Equal(links.Keys.Count, links.Keys.Distinct().Count());
        Assert.Equal(checkout.Keys.Count, checkout.Keys.Distinct().Count());
        var registeredRules = provider.GetServices<DefaultRules>().Select(rule => rule.Rules.ToString()).ToArray();
        Assert.Contains(registeredRules, rules => rules.Contains("TST_USD", StringComparison.Ordinal));
        Assert.Contains(registeredRules, rules => rules.Contains("TST_BTC", StringComparison.Ordinal));
    }

    private static AssetDescriptor NativeAssetDescriptor(ChainDescriptor chain) =>
        new(
            chain.Key,
            AssetId.Native,
            chain.Native.Code,
            chain.Native.Name,
            chain.Native.Symbol,
            chain.PaymentMethodIdFor(chain.Native.Code),
            chain.Native.InvoiceDivisibility,
            chain.Native.Decimals,
            chain.Native.LogoDataUri);

    private sealed class TestAssetCatalog(IReadOnlyCollection<AssetDescriptor> assets) : IAssetCatalog
    {
        public AssetDescriptor? Find(ChainKey chainKey, AssetId asset) =>
            assets.FirstOrDefault(candidate => candidate.ChainKey == chainKey && candidate.Id == asset);
    }

    private sealed class UnusedEndpointFactory : IEvmEndpointFactory
    {
        public EvmEndpoint Create(
            Uri rpcUrl,
            int multicallChunkSize,
            IReadOnlyList<KeyValuePair<string, string>>? rpcHeaders = null) =>
            throw new NotSupportedException();

        public EvmEndpoint Create(
            Uri rpcUrl,
            int multicallChunkSize,
            string multicallAddress,
            IReadOnlyList<KeyValuePair<string, string>>? rpcHeaders = null) =>
            throw new NotSupportedException();
    }

    private sealed class UnusedAllocator : IAddressAllocator
    {
        public Task<Vault> GetOrAllocate(
            ChainStoreContext ctx,
            string invoiceId,
            IReadOnlyCollection<AssetId> assets,
            DateTimeOffset expiresAt,
            CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Vault> GetOrAllocate(
            ChainStoreContext ctx,
            string invoiceId,
            IReadOnlyCollection<AssetId> assets,
            DateTimeOffset expiresAt,
            DateTimeOffset lifecycleCheckAt,
            CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class UnusedValidator : IChainConfigValidator
    {
        public Task<ConfigValidationResult> Validate(
            ChainDescriptor chain,
            string storeId,
            ChainPaymentMethodConfig input,
            ChainPaymentMethodConfig? previous,
            string? rpcHeaders = null,
            CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class UnusedStoreSettings : IChainStoreSettings
    {
        public ChainPaymentMethodConfig? GetConfig(StoreData store, ChainDescriptor chain) => null;
        public bool IsEnabled(StoreData store, ChainDescriptor chain) => true;
        public Task<ChainStoreContext?> GetContext(string storeId, ChainKey chainKey) =>
            Task.FromResult<ChainStoreContext?>(null);
        public Task<string?> GetRpcHeaders(string storeId, ChainKey chainKey) => Task.FromResult<string?>(null);
        public Task SaveEndpoint(ChainStoreContext context, CancellationToken ct = default) =>
            Task.CompletedTask;
        public Task ClearEndpoint(string storeId, ChainKey chainKey, CancellationToken ct = default) =>
            Task.CompletedTask;
        public Task<int> GetRequiredConfirmations(string storeId, ChainKey chainKey) => Task.FromResult(1);
    }
}
