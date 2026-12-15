using System.Globalization;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using BTCPayServer.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MultiChainPayments.Tests.TestDoubles;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class AddressAllocatorTests
{
    private const string Wallet = "0x1111111111111111111111111111111111111111";
    private const string Factory = "0x2222222222222222222222222222222222222222";
    private const string InitCodeHash = "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public async Task AllocationTrustsNextIndexWithoutChainChecks()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = BuiltInChains.Ethereum;
        var simulator = new ChainSimulator
        {
            Failure = operation => operation is "GetBalances" or "GetAccountKinds" or "ScanIncoming"
                ? new ChainRpcException("Chain checks must not run during allocation.")
                : null
        };
        var store = new InMemoryVaultStore();
        var watches = new InMemoryVaultAssetStore();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await store.UpsertScope(new VaultScope
        {
            StoreId = "store", ChainKey = chain.Key, Wallet = Wallet, Factory = Factory, NextIndex = 0,
            UpdatedAt = time.GetUtcNow()
        }, ct);
        var (allocator, _) = CreateAllocator(chain, simulator, store, watches, time);

        var allocation = await allocator.GetOrAllocate(
            Context(chain), "invoice", [AssetId.Native], time.GetUtcNow().AddDays(1), ct);

        Assert.Equal(0, allocation.Idx);
    }

    [Fact]
    public async Task InvoiceReusesOneAddressForNativeAndFungibleTokensOnTheSameChain()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = BuiltInChains.Ethereum;
        var simulator = new ChainSimulator();
        var store = new InMemoryVaultStore();
        var watches = new InMemoryVaultAssetStore();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await store.UpsertScope(new VaultScope
        {
            StoreId = "store", ChainKey = chain.Key, Wallet = Wallet, Factory = Factory, NextIndex = 0,
            UpdatedAt = time.GetUtcNow()
        }, ct);
        var (allocator, _) = CreateAllocator(chain, simulator, store, watches, time);

        var native = await allocator.GetOrAllocate(
            Context(chain), "invoice", [AssetId.Native], time.GetUtcNow().AddDays(1), ct);
        var firstToken = await allocator.GetOrAllocate(
            Context(chain), "invoice",
            [AssetId.FungibleToken("0x3333333333333333333333333333333333333333", EvmAddressCodec.Instance)],
            time.GetUtcNow().AddDays(1), ct);
        var secondToken = await allocator.GetOrAllocate(
            Context(chain), "invoice",
            [AssetId.FungibleToken("0x4444444444444444444444444444444444444444", EvmAddressCodec.Instance)],
            time.GetUtcNow().AddDays(1), ct);

        Assert.Equal(native.Idx, firstToken.Idx);
        Assert.Equal(native.Idx, secondToken.Idx);
        Assert.Equal(native.Address, firstToken.Address);
        Assert.Equal(native.Address, secondToken.Address);
        Assert.Equal(1, (await store.GetScope("store", chain.Key, ct))!.NextIndex);
        Assert.Equal(3, (await watches.GetVaultAssets("store", "invoice", chain.Key, ct)).Count);
    }

    [Fact]
    public async Task AllocationStartBlockUsesLatestHeadAndCheckpointWithoutExtraReadsForSiblingAssets()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = BuiltInChains.Ethereum;
        var simulator = new ChainSimulator { Head = 10, HeadHash = "head-10" };
        var store = new InMemoryVaultStore();
        var watches = new InMemoryVaultAssetStore();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await store.UpsertScope(new VaultScope
        {
            StoreId = "store", ChainKey = chain.Key, Wallet = Wallet, Factory = Factory, NextIndex = 0,
            UpdatedAt = time.GetUtcNow()
        }, ct);
        await watches.SaveLastBlock(
            chain.Key, Context(chain).RpcUrl.AbsoluteUri, chain.NetworkId.ToString(CultureInfo.InvariantCulture), 12, ct);
        var (allocator, _) = CreateAllocator(chain, simulator, store, watches, time);

        var native = await allocator.GetOrAllocate(
            Context(chain), "invoice", [AssetId.Native], time.GetUtcNow().AddDays(1), ct);
        var token = await allocator.GetOrAllocate(
            Context(chain), "invoice",
            [AssetId.FungibleToken("0x3333333333333333333333333333333333333333", EvmAddressCodec.Instance)],
            time.GetUtcNow().AddDays(1), ct);

        Assert.Equal(12, native.StartBlock);
        Assert.Equal(native.StartBlock, token.StartBlock);
        Assert.Equal(1, simulator.OperationCounts["GetHead"]);
    }

    [Fact]
    public async Task MissingStateStartsRecoveryInBackgroundAndBlocksAllocation()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = BuiltInChains.Ethereum;
        var simulator = new ChainSimulator
        {
            Latency = TimeSpan.FromMilliseconds(100),
            Failure = operation => operation == "GetVaultUsage"
                ? new ChainRpcException("temporary RPC failure", transient: true)
                : null
        };
        var store = new InMemoryVaultStore();
        var watches = new InMemoryVaultAssetStore();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (allocator, recovery) = CreateAllocator(chain, simulator, store, watches, time);

        await Assert.ThrowsAsync<PaymentMethodUnavailableException>(() => allocator.GetOrAllocate(
            Context(chain), "invoice", [AssetId.Native], time.GetUtcNow().AddDays(1), ct));

        Assert.Empty(store.Vaults);
        Assert.Empty(await watches.GetVaultAssets("store", "invoice", chain.Key, ct));
        Assert.True(recovery.IsRunning("store", chain.Key));

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (recovery.GetStatus("store", chain.Key)?.State == IndexRecoveryState.Running &&
               DateTimeOffset.UtcNow < deadline)
            await Task.Delay(20, ct);
        Assert.Equal(IndexRecoveryState.Failed, recovery.GetStatus("store", chain.Key)?.State);
    }

    [Fact]
    public async Task ExistingAllocationKeepsItsOriginalScopeAfterFactoryChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = BuiltInChains.Ethereum;
        const string previousFactory = "0x3333333333333333333333333333333333333333";
        var simulator = new ChainSimulator { Latency = TimeSpan.FromMilliseconds(100) };
        var store = new InMemoryVaultStore();
        var watches = new InMemoryVaultAssetStore();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await store.UpsertScope(new VaultScope
        {
            StoreId = "store", ChainKey = chain.Key, Wallet = Wallet, Factory = previousFactory, NextIndex = 1,
            UpdatedAt = time.GetUtcNow()
        }, ct);
        await store.InsertAllocation(new Vault
        {
            StoreId = "store",
            InvoiceId = "invoice",
            ChainKey = chain.Key,
            Wallet = Wallet,
            Factory = previousFactory,
            Idx = 0,
            Address = "0x5555555555555555555555555555555555555555",
            CreatedAt = time.GetUtcNow()
        }, ct);
        var (allocator, recovery) = CreateAllocator(chain, simulator, store, watches, time);

        var allocation = await allocator.GetOrAllocate(
            Context(chain), "invoice", [AssetId.Native], time.GetUtcNow().AddDays(1), ct);

        Assert.Equal("0x5555555555555555555555555555555555555555", allocation.Address);
        Assert.False(recovery.IsRunning("store", chain.Key));
        Assert.Single(store.Vaults);
        Assert.Single(await watches.GetVaultAssets("store", "invoice", chain.Key, ct));
    }

    [Fact]
    public async Task ChangingFactoryPreservesExistingInvoiceAndUsesNewFactoryAfterRecovery()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = BuiltInChains.Ethereum;
        const string newFactory = "0x4444444444444444444444444444444444444444";
        var simulator = new ChainSimulator();
        var store = new InMemoryVaultStore();
        var watches = new InMemoryVaultAssetStore();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var deriver = new Create2Deriver(0xff, EvmAddressCodec.Instance);
        var previousAddress = deriver.Predict(new VaultDeployment(Factory, InitCodeHash), Wallet, 0);
        await store.UpsertScope(new VaultScope
        {
            StoreId = "store", ChainKey = chain.Key, Wallet = Wallet, Factory = Factory, NextIndex = 1,
            UpdatedAt = time.GetUtcNow()
        }, ct);
        await store.InsertAllocation(new Vault
        {
            StoreId = "store",
            InvoiceId = "previous-invoice",
            ChainKey = chain.Key,
            Wallet = Wallet,
            Factory = Factory,
            Idx = 0,
            Address = previousAddress,
            CreatedAt = time.GetUtcNow()
        }, ct);
        var (allocator, recovery) = CreateAllocator(chain, simulator, store, watches, time, newFactory);
        var context = new ChainStoreContext("store", chain, Wallet, newFactory, new Uri("https://rpc.example"));
        var expiresAt = time.GetUtcNow().AddDays(1);

        await Assert.ThrowsAsync<PaymentMethodUnavailableException>(() => allocator.GetOrAllocate(
            context, "new-invoice", [AssetId.Native], expiresAt, ct));

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (recovery.IsRunning("store", chain.Key) && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(20, ct);
        Assert.Equal(IndexRecoveryState.Completed, recovery.GetStatus("store", chain.Key)?.State);

        var previousAllocation = await allocator.GetOrAllocate(
            context, "previous-invoice", [AssetId.Native], expiresAt, ct);
        var newAllocation = await allocator.GetOrAllocate(
            context, "new-invoice", [AssetId.Native], expiresAt, ct);

        Assert.Equal(previousAddress, previousAllocation.Address);
        Assert.Equal(Factory, previousAllocation.Factory);
        Assert.Equal(0, newAllocation.Idx);
        Assert.Equal(newFactory, newAllocation.Factory);
        Assert.Equal(deriver.Predict(new VaultDeployment(newFactory, InitCodeHash), Wallet, 0),
            newAllocation.Address);
        Assert.NotEqual(previousAllocation.Address, newAllocation.Address);
        Assert.Single(await watches.GetVaultAssets("store", "previous-invoice", chain.Key, ct));
        Assert.Single(await watches.GetVaultAssets("store", "new-invoice", chain.Key, ct));
    }

    [Fact]
    public async Task SameInvoiceAllocatesIndependentlyOnTwoChains()
    {
        var ct = TestContext.Current.CancellationToken;
        var ethereum = BuiltInChains.Ethereum;
        const string secondaryFactory = "0x4444444444444444444444444444444444444444";
        var secondary = new ChainDescriptor(
            new ChainKey("secondary"),
            "Secondary",
            ChainFamily.Evm,
            8453,
            new NativeAsset("SND", "Secondary", "S", 6, 6, "", null),
            new ChainTiming(TimeSpan.FromSeconds(2), 1),
            "https://explorer.example/tx/{0}",
            "Secondary",
            new VaultDeployment(secondaryFactory, InitCodeHash));
        var chains = new[] { ethereum, secondary };
        var simulator = new ChainSimulator();
        var store = new InMemoryVaultStore();
        var watches = new InMemoryVaultAssetStore();
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-10-30T00:00:00Z"));
        foreach (var chain in chains)
        {
            await store.UpsertScope(new VaultScope
            {
                StoreId = "store",
                ChainKey = chain.Key,
                Wallet = Wallet,
                Factory = chain == secondary ? secondaryFactory : Factory,
                NextIndex = 0,
                UpdatedAt = time.GetUtcNow()
            }, ct);
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BTCPAY_MCPAY_ETHEREUM_FACTORY"] = Factory,
            ["BTCPAY_MCPAY_ETHEREUM_INIT_CODE_HASH"] = InitCodeHash,
            ["BTCPAY_MCPAY_SECONDARY_FACTORY"] = secondaryFactory,
            ["BTCPAY_MCPAY_SECONDARY_INIT_CODE_HASH"] = InitCodeHash
        }).Build();
        var family = new SimulatedEvmFamily(simulator);
        var familyRegistry = new ChainFamilyRegistry([family]);
        var chainOptions = new ChainOptionsRegistry(
            chains.Select(chain => ChainOptions.From(configuration, chain)));
        var options = new MultiChainPaymentsOptions();
        var recovery = new IndexRecovery(
            store, familyRegistry, chainOptions, new NoOpAssetDisabler(), options, time,
            NullLogger<IndexRecovery>.Instance);
        var allocator = new AddressAllocator(
            store, watches, familyRegistry, recovery, chainOptions, time);

        var ethereumAllocation = await allocator.GetOrAllocate(
            new ChainStoreContext("store", ethereum, Wallet, Factory, new Uri("https://eth.example/rpc")),
            "invoice",
            [AssetId.Native],
            time.GetUtcNow().AddDays(1),
            ct);
        var secondaryAllocation = await allocator.GetOrAllocate(
            new ChainStoreContext("store", secondary, Wallet, secondaryFactory, new Uri("https://secondary.example/rpc")),
            "invoice",
            [AssetId.Native],
            time.GetUtcNow().AddDays(1),
            ct);

        Assert.Equal(0, ethereumAllocation.Idx);
        Assert.Equal(0, secondaryAllocation.Idx);
        Assert.NotEqual(ethereumAllocation.Address, secondaryAllocation.Address);
        Assert.Equal(2, store.Vaults.Count);
        Assert.Single(await watches.GetVaultAssets("store", "invoice", ethereum.Key, ct));
        Assert.Single(await watches.GetVaultAssets("store", "invoice", secondary.Key, ct));
        Assert.Equal(1, (await store.GetScope("store", ethereum.Key, ct))!.NextIndex);
        Assert.Equal(1, (await store.GetScope("store", secondary.Key, ct))!.NextIndex);
    }

    private static (AddressAllocator Allocator, IndexRecovery Recovery) CreateAllocator(
        ChainDescriptor chain,
        ChainSimulator simulator,
        InMemoryVaultStore store,
        InMemoryVaultAssetStore watches,
        TimeProvider time,
        string deploymentFactory = Factory)
    {
        var family = new SimulatedEvmFamily(simulator);
        var familyRegistry = new ChainFamilyRegistry([family]);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"BTCPAY_MCPAY_{chain.Key.Value.ToUpperInvariant()}_FACTORY"] = deploymentFactory,
            [$"BTCPAY_MCPAY_{chain.Key.Value.ToUpperInvariant()}_INIT_CODE_HASH"] = InitCodeHash
        }).Build();
        var chainOptions = new ChainOptionsRegistry([ChainOptions.From(configuration, chain)]);
        var options = new MultiChainPaymentsOptions();
        var recovery = new IndexRecovery(
            store, familyRegistry, chainOptions, new NoOpAssetDisabler(), options, time,
            NullLogger<IndexRecovery>.Instance);
        var allocator = new AddressAllocator(
            store, watches, familyRegistry, recovery, chainOptions, time);
        return (allocator, recovery);
    }

    private static ChainStoreContext Context(ChainDescriptor chain) =>
        new("store", chain, Wallet, Factory, new Uri("https://rpc.example"));

    private sealed class NoOpAssetDisabler : IStoreAssetDisabler
    {
        public Task Disable(string storeId, ChainKey chainKey, AssetId asset, CancellationToken ct = default) =>
            Task.CompletedTask;
    }
}
