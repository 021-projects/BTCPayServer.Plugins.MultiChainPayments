using System.Security.Claims;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MultiChainPayments.Tests.TestDoubles;
using Newtonsoft.Json.Linq;
using Xunit;
using InvoiceStatus = BTCPayServer.Client.Models.InvoiceStatus;

namespace MultiChainPayments.Tests;

public sealed class VaultPaymentMethodHandlerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-30T00:00:00Z");
    private const string Wallet = "0x1111111111111111111111111111111111111111";
    private const string Factory = "0x2222222222222222222222222222222222222222";
    private const string Address = "0x3333333333333333333333333333333333333333";
    private const string Token = "0x4444444444444444444444444444444444444444";

    [Fact]
    public async Task NativeHandlerSetsRateFieldsAndConfiguresPromptDetails()
    {
        var chain = BuiltInChains.Ethereum;
        var asset = new AssetDescriptor(
            chain.Key, AssetId.Native, chain.Native.Code, chain.Native.Name, chain.Native.Symbol,
            chain.PaymentMethodIdFor(chain.Native.Code), chain.Native.InvoiceDivisibility,
            chain.Native.Decimals, chain.Native.LogoDataUri);
        var allocation = Allocation(chain);
        var allocator = new CapturingAllocator(allocation);
        var context = CreateContext(
            chain,
            asset,
            allocator,
            new StaticStoreSettings(new ChainStoreContext(
                "store", chain, Wallet, Factory, new Uri("https://rpc.example"))),
            new FakeChainConfigValidator(),
            JObject.FromObject(new ChainPaymentMethodConfig
            {
                Wallet = Wallet,
                NetworkId = chain.NetworkId
            }));
        context.Prompt.PaymentMethodFee = 5;

        await context.Handler.BeforeFetchingRates(context);
        Assert.Equal(chain.Native.Code, context.Prompt.Currency);
        Assert.Equal(chain.Native.InvoiceDivisibility, context.Prompt.Divisibility);
        Assert.Null(context.Prompt.RateDivisibility);
        Assert.Equal(0, context.Prompt.PaymentMethodFee);

        await context.Handler.ConfigurePrompt(context);

        Assert.Equal(Address, context.Prompt.Destination);
        Assert.Equal([Address], context.TrackedDestinations);
        Assert.Equal([AssetId.Native], allocator.RequestedAssets);
        Assert.Equal("store", allocator.StoreContext!.StoreId);
        Assert.Equal("invoice", allocator.InvoiceId);
        var details = ((VaultPaymentMethodHandler)context.Handler)
            .ParsePromptDetails(context.Prompt.Details);
        Assert.Equal(1UL, details.NetworkId);
        Assert.Equal(7, details.Index);
        Assert.Equal(Factory, details.Factory);
        Assert.Equal(chain.Native.Code, details.Currency);
        Assert.Null(details.Contract);
    }

    [Fact]
    public async Task TokenHandlerUsesTokenDivisibilityAndWritesTokenPromptData()
    {
        var chain = BuiltInChains.Ethereum;
        var tokenAsset = AssetId.FungibleToken(Token, EvmAddressCodec.Instance);
        var asset = new AssetDescriptor(
            chain.Key, tokenAsset, "USDT", "USD Tether", "₮",
            "USDT-ETH", 6, 6, null);
        var handler = CreateHandler(
            chain,
            asset,
            new CapturingAllocator(Allocation(chain)),
            new StaticStoreSettings(new ChainStoreContext(
                "store", chain, Wallet, Factory, new Uri("https://rpc.example"))),
            new FakeChainConfigValidator());
        var context = CreatePaymentContext(
            handler,
            JObject.FromObject(new FungibleTokenStoreConfiguration { Enabled = true }));

        await handler.BeforeFetchingRates(context);
        Assert.Equal(asset.Code, context.Prompt.Currency);
        Assert.Equal(asset.InvoiceDivisibility, context.Prompt.Divisibility);
        await handler.ConfigurePrompt(context);

        var details = handler.ParsePromptDetails(context.Prompt.Details);
        Assert.Equal(Token, details.Contract);
        Assert.Equal(asset.Code, details.Currency);
        Assert.Equal(asset.InvoiceDivisibility, details.Divisibility);
        Assert.Equal(asset.Decimals, details.RealDivisibility);
    }

    [Fact]
    public async Task FreshAllocationUsesZeroBaselineAndCreditsAddressBalance()
    {
        var chain = BuiltInChains.Ethereum;
        var expectedAddress = new Create2Deriver(0xff, EvmAddressCodec.Instance).Predict(
            new VaultDeployment(Factory, "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
            Wallet, 0);
        var simulator = new ChainSimulator { Head = 100, HeadHash = "head" };
        simulator.SetBalance(expectedAddress, AssetId.Native, 123);
        simulator.SetTransactionHashes(expectedAddress, AssetId.Native,
            "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        var allocations = new InMemoryVaultStore();
        var watches = new InMemoryVaultAssetStore();
        var time = new FakeTimeProvider(Now);
        var chainFamily = new SimulatedEvmFamily(simulator);
        var families = new ChainFamilyRegistry([chainFamily]);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BTCPAY_MCPAY_ETHEREUM_FACTORY"] = Factory,
            ["BTCPAY_MCPAY_ETHEREUM_INIT_CODE_HASH"] =
                "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
        }).Build();
        var chainOptions = new ChainOptionsRegistry([ChainOptions.From(configuration, chain)]);
        await allocations.UpsertScope(new VaultScope
        {
            StoreId = "store",
            ChainKey = chain.Key,
            Wallet = Wallet,
            Factory = Factory,
            NextIndex = 0,
            UpdatedAt = Now
        }, TestContext.Current.CancellationToken);
        var recovery = new IndexRecovery(
            allocations, families, chainOptions, new NoOpAssetDisabler(),
            new MultiChainPaymentsOptions(), time, NullLogger<IndexRecovery>.Instance);
        var allocator = new AddressAllocator(allocations, watches, families, recovery, chainOptions, time);
        var asset = new AssetDescriptor(
            chain.Key, AssetId.Native, chain.Native.Code, chain.Native.Name, chain.Native.Symbol,
            chain.PaymentMethodIdFor(chain.Native.Code), chain.Native.InvoiceDivisibility,
            chain.Native.Decimals, chain.Native.LogoDataUri);
        var handler = new VaultPaymentMethodHandler(
            chain, asset, allocator, new FakeChainConfigValidator(),
            new StaticStoreSettings(new ChainStoreContext(
                "store", chain, Wallet, Factory, new Uri("https://rpc.example"))),
            families, time, NullLogger<VaultPaymentMethodHandler>.Instance);
        var context = CreatePaymentContext(handler, JObject.FromObject(new ChainPaymentMethodConfig
        {
            Wallet = Wallet,
            NetworkId = 1UL
        }));

        await handler.ConfigurePrompt(context);

        Assert.Equal(expectedAddress, context.Prompt.Destination);
        var invoices = new FakeInvoiceGateway();
        invoices.AddInvoice(new InvoiceSnapshot(
            "invoice", "store", InvoiceStatus.Processing, Now.AddDays(1), Now.AddDays(8), default, [], Now)
        {
            RequiredConfirmations = 14
        });
        var reconciler = new BalanceReconciler(
            watches, invoices,
            ChainRegistry.From(new ConfigurationBuilder().Build()), families, chainOptions,
            new SingleAssetCatalog(asset), new ChainWatchStatus(), NullLogger<BalanceReconciler>.Instance);
        var cancellationToken = TestContext.Current.CancellationToken;
        var watch = Assert.Single(await watches.GetVaultAssets("store", "invoice", chain.Key, cancellationToken));
        var invoice = (await invoices.Load(["invoice"], cancellationToken))["invoice"];

        await reconciler.Reconcile(
            simulator, new HeadInfo(100, "head"), [new WatchWork(watch, invoice)], Now, cancellationToken);

        Assert.Single((await invoices.Load(["invoice"], cancellationToken))["invoice"].Payments);
        Assert.Equal(new System.Numerics.BigInteger(123),
            Assert.Single(await watches.GetVaultAssets("store", "invoice", chain.Key, cancellationToken)).LastObservedBalance);
    }

    [Fact]
    public async Task ConfiguredPaymentMethodWithoutStoreContextIsUnavailable()
    {
        var chain = BuiltInChains.Ethereum;
        var asset = new AssetDescriptor(
            chain.Key, AssetId.Native, chain.Native.Code, chain.Native.Name, chain.Native.Symbol,
            chain.PaymentMethodIdFor(chain.Native.Code), chain.Native.InvoiceDivisibility,
            chain.Native.Decimals, null);
        var handler = CreateHandler(
            chain,
            asset,
            new CapturingAllocator(Allocation(chain)),
            new StaticStoreSettings(null),
            new FakeChainConfigValidator());
        var context = CreatePaymentContext(
            handler,
            JObject.FromObject(new ChainPaymentMethodConfig
            {
                Wallet = Wallet,
                NetworkId = chain.NetworkId
            }));

        await Assert.ThrowsAsync<PaymentMethodUnavailableException>(() => handler.ConfigurePrompt(context));
    }

    [Fact]
    public async Task NativeConfigValidationMapsEachValidatorErrorToItsField()
    {
        var chain = BuiltInChains.Ethereum;
        var asset = new AssetDescriptor(
            chain.Key, AssetId.Native, chain.Native.Code, chain.Native.Name, chain.Native.Symbol,
            chain.PaymentMethodIdFor(chain.Native.Code), chain.Native.InvoiceDivisibility,
            chain.Native.Decimals, null);
        var validation = new ConfigValidationResult();
        validation.Error(nameof(ChainPaymentMethodConfig.Wallet), "wallet error");
        validation.Error(nameof(ChainPaymentMethodConfig.RpcUrl), "rpc error");
        var validator = new FakeChainConfigValidator(validation);
        var handler = CreateHandler(
            chain,
            asset,
            new CapturingAllocator(Allocation(chain)),
            new StaticStoreSettings(null),
            validator);
        var modelState = new ModelStateDictionary();
        var context = new PaymentMethodConfigValidationContext(
            null!,
            modelState,
            JObject.FromObject(new ChainPaymentMethodConfig
            {
                Wallet = Wallet,
                NetworkId = 1UL,
                RpcUrl = "https://rpc.example"
            }),
            new ClaimsPrincipal(new ClaimsIdentity()),
            null,
            new StoreData { Id = "store" });

        await handler.ValidatePaymentMethodConfig(context);

        Assert.Equal("wallet error", Assert.Single(modelState[nameof(ChainPaymentMethodConfig.Wallet)]!.Errors).ErrorMessage);
        Assert.Equal("rpc error", Assert.Single(modelState[nameof(ChainPaymentMethodConfig.RpcUrl)]!.Errors).ErrorMessage);
    }

    private static PaymentMethodContext CreateContext(
        ChainDescriptor chain,
        AssetDescriptor asset,
        CapturingAllocator allocator,
        IChainStoreSettings settings,
        IChainConfigValidator validator,
        JObject config)
    {
        var handler = CreateHandler(chain, asset, allocator, settings, validator);
        return CreatePaymentContext(handler, config);
    }

    private static PaymentMethodContext CreatePaymentContext(
        VaultPaymentMethodHandler handler,
        JObject config) =>
        new(
            new StoreData { Id = "store" },
            new StoreBlob(),
            config,
            handler,
            new InvoiceEntity
            {
                Id = "invoice",
                StoreId = "store",
                Currency = "USD",
                InvoiceTime = Now,
                ExpirationTime = Now.AddMinutes(15)
            },
            new InvoiceLogs(),
            null!);

    private static VaultPaymentMethodHandler CreateHandler(
        ChainDescriptor chain,
        AssetDescriptor asset,
        CapturingAllocator allocator,
        IChainStoreSettings settings,
        IChainConfigValidator validator) =>
        new(
            chain,
            asset,
            allocator,
            validator,
            settings,
            new ChainFamilyRegistry([new SimulatedEvmFamily(new ChainSimulator())]),
            new FakeTimeProvider(Now),
            NullLogger<VaultPaymentMethodHandler>.Instance);

    private static Vault Allocation(ChainDescriptor chain) => new()
    {
        StoreId = "store",
        InvoiceId = "invoice",
        ChainKey = chain.Key,
        Wallet = Wallet,
        Factory = Factory,
        Idx = 7,
        Address = Address,
        CreatedAt = Now
    };

    private sealed class CapturingAllocator(Vault allocation) : IAddressAllocator
    {
        public ChainStoreContext? StoreContext { get; private set; }
        public string? InvoiceId { get; private set; }
        public IReadOnlyCollection<AssetId> RequestedAssets { get; private set; } = [];

        public Task<Vault> GetOrAllocate(
            ChainStoreContext ctx,
            string invoiceId,
            IReadOnlyCollection<AssetId> assets,
            DateTimeOffset expiresAt,
            CancellationToken ct = default)
        {
            StoreContext = ctx;
            InvoiceId = invoiceId;
            RequestedAssets = assets;
            return Task.FromResult(allocation);
        }

        public Task<Vault> GetOrAllocate(
            ChainStoreContext ctx,
            string invoiceId,
            IReadOnlyCollection<AssetId> assets,
            DateTimeOffset expiresAt,
            DateTimeOffset lifecycleCheckAt,
            CancellationToken ct = default) =>
            GetOrAllocate(ctx, invoiceId, assets, expiresAt, ct);
    }

    private sealed class StaticStoreSettings(ChainStoreContext? context) : IChainStoreSettings
    {
        public ChainPaymentMethodConfig? GetConfig(StoreData store, ChainDescriptor chain) => null;
        public bool IsEnabled(StoreData store, ChainDescriptor chain) => true;
        public Task<ChainStoreContext?> GetContext(string storeId, ChainKey chainKey) =>
            Task.FromResult(context);
        public Task<string?> GetRpcHeaders(string storeId, ChainKey chainKey) =>
            Task.FromResult(context is null || context.RpcHeaders is null
                ? null
                : string.Join("\n", context.RpcHeaders.Select(header => $"{header.Key}: {header.Value}")));
        public Task SaveEndpoint(ChainStoreContext value, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearEndpoint(string storeId, ChainKey chainKey, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> GetRequiredConfirmations(string storeId, ChainKey chainKey) => Task.FromResult(1);
    }

    private sealed class FakeChainConfigValidator(ConfigValidationResult? result = null) : IChainConfigValidator
    {
        public Task<ConfigValidationResult> Validate(
            ChainDescriptor chain,
            string storeId,
            ChainPaymentMethodConfig input,
            ChainPaymentMethodConfig? previous,
            string? rpcHeaders = null,
            CancellationToken ct = default) =>
            Task.FromResult(result ?? new ConfigValidationResult { Config = input });
    }

    private sealed class NoOpAssetDisabler : IStoreAssetDisabler
    {
        public Task Disable(string storeId, ChainKey chainKey, AssetId asset, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class SingleAssetCatalog(AssetDescriptor asset) : IAssetCatalog
    {
        public AssetDescriptor? Find(ChainKey chainKey, AssetId id) =>
            chainKey == asset.ChainKey && id == asset.Id ? asset : null;
    }
}
