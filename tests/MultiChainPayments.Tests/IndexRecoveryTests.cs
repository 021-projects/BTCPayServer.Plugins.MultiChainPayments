using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MultiChainPayments.Tests.TestDoubles;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class IndexRecoveryTests
{
    private const string Wallet = "0x1111111111111111111111111111111111111111";
    private const string Factory = "0x2222222222222222222222222222222222222222";
    private const string InitCodeHash = "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public async Task ScansUntilHundredUnusedAddressesAndSkipsAlreadyAllocatedIndexes()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = BuiltInChains.Ethereum;
        var simulator = new ChainSimulator();
        var store = new InMemoryVaultStore();
        var family = new SimulatedEvmFamily(simulator);
        var deriver = new Create2Deriver(0xff, EvmAddressCodec.Instance);
        var deployment = new VaultDeployment(Factory, InitCodeHash);
        simulator.SetVaultUsage(deriver.Predict(deployment, Wallet, 4), true);
        simulator.SetVaultUsage(deriver.Predict(deployment, Wallet, 9), true);
        await store.InsertAllocation(new Vault
        {
            StoreId = "store", InvoiceId = "invoice", ChainKey = chain.Key,
            Wallet = Wallet, Factory = Factory, Idx = 10,
            Address = deriver.Predict(deployment, Wallet, 10),
            CreatedAt = DateTimeOffset.UtcNow
        }, ct);
        var recovery = CreateRecovery(chain, simulator, store, new MultiChainPaymentsOptions());

        var result = await recovery.Scan(simulator, Context(chain), currentNextIndexIfSameWallet: 0, ct);

        Assert.Equal(new RecoveryResult(11, 110, false), result);
        Assert.Equal(11, simulator.VaultUsageBatches.Count);
        Assert.All(simulator.VaultUsageBatches, batch => Assert.Equal(IndexRecovery.RecoveryChunkSize, batch.Count));
    }

    [Fact]
    public async Task ScanCapIsReportedAndRecoveryNeverLowersAnUnchangedWalletIndex()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = BuiltInChains.Ethereum;
        var simulator = new ChainSimulator();
        var store = new InMemoryVaultStore();
        var deriver = new Create2Deriver(0xff, EvmAddressCodec.Instance);
        var deployment = new VaultDeployment(Factory, InitCodeHash);
        foreach (var address in deriver.PredictRange(deployment, Wallet, 0, IndexRecovery.RecoveryChunkSize))
            simulator.SetVaultUsage(address, true);
        var recovery = CreateRecovery(chain, simulator, store,
            new MultiChainPaymentsOptions { MaxRecoveryScan = IndexRecovery.RecoveryChunkSize });

        var result = await recovery.Scan(simulator, Context(chain), currentNextIndexIfSameWallet: 150, ct);

        Assert.True(result.CapReached);
        Assert.Equal(IndexRecovery.RecoveryChunkSize, result.Scanned);
        Assert.Equal(150, result.NextIndex);
    }

    [Fact]
    public async Task TriggerRunsRecoveryInBackgroundAndExposesCompletionStatus()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = BuiltInChains.Ethereum;
        var simulator = new ChainSimulator { Latency = TimeSpan.FromMilliseconds(50) };
        var store = new InMemoryVaultStore();
        var recovery = CreateRecovery(chain, simulator, store, new MultiChainPaymentsOptions());
        var context = Context(chain);
        simulator.SetVaultUsage(
            new Create2Deriver(0xff, EvmAddressCodec.Instance)
                .Predict(new VaultDeployment(Factory, InitCodeHash), Wallet, 0),
            true);

        recovery.Trigger(context);

        Assert.True(recovery.IsRunning(context.StoreId, context.ChainKey));
        Assert.Equal(IndexRecoveryState.Running, recovery.GetStatus(context.StoreId, context.ChainKey)?.State);

        var progressDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (recovery.GetStatus(context.StoreId, context.ChainKey)?.CurrentIndex != IndexRecovery.RecoveryChunkSize &&
               DateTimeOffset.UtcNow < progressDeadline)
            await Task.Delay(10, ct);
        Assert.Equal(IndexRecovery.RecoveryChunkSize,
            recovery.GetStatus(context.StoreId, context.ChainKey)?.CurrentIndex);
        Assert.Equal(IndexRecovery.RecoveryChunkSize - 1,
            recovery.GetStatus(context.StoreId, context.ChainKey)?.UnusedAddressesScanned);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (recovery.IsRunning(context.StoreId, context.ChainKey) && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(20, ct);

        var status = recovery.GetStatus(context.StoreId, context.ChainKey);
        Assert.False(recovery.IsRunning(context.StoreId, context.ChainKey));
        Assert.Equal(IndexRecoveryState.Completed, status?.State);
        Assert.NotNull(status?.NextIndex);
    }

    [Fact]
    public async Task RecoveryFailsWhenScopeBelongsToAnotherStore()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = BuiltInChains.Ethereum;
        var simulator = new ChainSimulator();
        var store = new InMemoryVaultStore();
        await store.UpsertScope(new VaultScope
        {
            StoreId = "other-store",
            ChainKey = chain.Key,
            Wallet = Wallet,
            Factory = Factory
        }, ct);
        var recovery = CreateRecovery(chain, simulator, store, new MultiChainPaymentsOptions());
        var context = Context(chain);

        recovery.Trigger(context);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (recovery.IsRunning(context.StoreId, context.ChainKey) && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(20, ct);

        var status = recovery.GetStatus(context.StoreId, context.ChainKey);
        Assert.Equal(IndexRecoveryState.Failed, status?.State);
    }

    [Fact]
    public async Task TriggerCancelsAndReplacesAnActiveRecovery()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = BuiltInChains.Ethereum;
        var simulator = new ChainSimulator { Latency = TimeSpan.FromMilliseconds(30) };
        var store = new InMemoryVaultStore();
        var recovery = CreateRecovery(chain, simulator, store, new MultiChainPaymentsOptions());
        var firstContext = Context(chain);
        var latestContext = firstContext with { Wallet = "0x3333333333333333333333333333333333333333" };

        recovery.Trigger(firstContext);
        var startDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (recovery.GetStatus(firstContext.StoreId, firstContext.ChainKey)?.CurrentIndex is null &&
               DateTimeOffset.UtcNow < startDeadline)
            await Task.Delay(10, ct);
        Assert.Equal(0, recovery.GetStatus(firstContext.StoreId, firstContext.ChainKey)?.CurrentIndex);
        recovery.Trigger(latestContext);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (recovery.IsRunning(latestContext.StoreId, latestContext.ChainKey) &&
               DateTimeOffset.UtcNow < deadline)
            await Task.Delay(20, ct);

        Assert.Equal(IndexRecoveryState.Completed,
            recovery.GetStatus(latestContext.StoreId, latestContext.ChainKey)?.State);
        Assert.Equal(latestContext.Wallet,
            (await store.GetScope(latestContext.StoreId, latestContext.ChainKey, ct))?.Wallet);
    }

    [Fact]
    public async Task FailedAssetBalanceDisablesOnlyThatAssetAndRecoveryContinues()
    {
        var ct = TestContext.Current.CancellationToken;
        var chain = BuiltInChains.Ethereum;
        var simulator = new ChainSimulator();
        var store = new InMemoryVaultStore();
        var asset = AssetId.FungibleToken("0x3333333333333333333333333333333333333333", EvmAddressCodec.Instance);
        simulator.SetVaultUsageBalanceFailure(asset);
        var disabler = new RecordingAssetDisabler();
        var logs = new LogCapture();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs).SetMinimumLevel(LogLevel.Warning));
        var recovery = CreateRecovery(chain, simulator, store, new MultiChainPaymentsOptions(), disabler,
            loggerFactory.CreateLogger<IndexRecovery>());

        var result = await recovery.Scan(simulator, Context(chain), currentNextIndexIfSameWallet: 0, ct);

        Assert.Equal(100, result.Scanned);
        Assert.False(result.CapReached);
        Assert.Equal(asset, Assert.Single(disabler.DisabledAssets));
        Assert.Contains(logs.Entries, entry =>
            entry.Contains(Context(chain).Wallet, StringComparison.Ordinal) &&
            entry.Contains(Context(chain).Factory, StringComparison.Ordinal) &&
            entry.Contains(Context(chain).RpcUrl.ToString(), StringComparison.Ordinal) &&
            entry.Contains(asset.Key, StringComparison.Ordinal) &&
            entry.Contains("simulated failure", StringComparison.Ordinal));
    }

    private static IndexRecovery CreateRecovery(
        ChainDescriptor chain,
        ChainSimulator simulator,
        InMemoryVaultStore store,
        MultiChainPaymentsOptions options,
        IStoreAssetDisabler? assetDisabler = null,
        ILogger<IndexRecovery>? logger = null)
    {
        var family = new SimulatedEvmFamily(simulator);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"BTCPAY_MCPAY_{chain.Key.Value.ToUpperInvariant()}_FACTORY"] = Factory,
            [$"BTCPAY_MCPAY_{chain.Key.Value.ToUpperInvariant()}_INIT_CODE_HASH"] = InitCodeHash
        }).Build();
        return new IndexRecovery(
            store,
            new ChainFamilyRegistry([family]),
            new ChainOptionsRegistry([ChainOptions.From(configuration, chain)]),
            assetDisabler ?? new RecordingAssetDisabler(),
            options,
            TimeProvider.System,
            logger ?? NullLogger<IndexRecovery>.Instance);
    }

    private static ChainStoreContext Context(ChainDescriptor chain) =>
        new("store", chain, Wallet, Factory, new Uri("https://rpc.example"));

    private sealed class RecordingAssetDisabler : IStoreAssetDisabler
    {
        public List<AssetId> DisabledAssets { get; } = [];

        public Task Disable(string storeId, ChainKey chainKey, AssetId asset, CancellationToken ct = default)
        {
            DisabledAssets.Add(asset);
            return Task.CompletedTask;
        }
    }
}
