using System.Globalization;
using System.Numerics;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MultiChainPayments.Tests.TestDoubles;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class WatchGroupLoopTests
{
    private static readonly ChainDescriptor Chain = BuiltInChains.Ethereum;
    private static readonly Uri RpcUrl = new("https://rpc.example/rpc");
    private const string Factory = "0x2222222222222222222222222222222222222222";
    private const string InitCodeHash = "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public async Task FirstCycleUsesHeadAsBaselineAndPersistsCheckpointAfterScanning()
    {
        var client = new ChainSimulator { Head = 100, HeadHash = "head-100" };
        client.SetBlockHash(100, "hash-100");
        var store = new InMemoryVaultAssetStore();
        var (loop, processor, _, group) = CreateLoop(client, store);
        var watch = await AddWatch(store);
        using var cancellation = new CancellationTokenSource();
        store.OnSaveLastBlock = block =>
        {
            if (block == 100)
                cancellation.Cancel();
        };

        await loop.RunAsync(
            group,
            _ => Task.FromResult<IReadOnlyList<VaultAsset>>([watch]),
            cancellation.Token);

        Assert.Single(processor.ReconciledWatches);
        Assert.Equal(100, await store.GetLastBlock(Chain.Key, CheckpointKey(), Chain.NetworkId.ToString(CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task CatchUpBeyondConfiguredLimitScansInRangesAndReconcilesAtHead()
    {
        var chainOptions = Options();
        var previousBlock = 10L;
        var head = previousBlock + chainOptions.CatchUpScanBlocks + 1;
        var client = new ChainSimulator { Head = head, HeadHash = $"head-{head}" };
        var store = new InMemoryVaultAssetStore();
        await store.SaveLastBlock(Chain.Key, CheckpointKey(), Chain.NetworkId.ToString(CultureInfo.InvariantCulture), previousBlock);
        var (loop, processor, _, group) = CreateLoop(client, store, chainOptions, maxLookback: 1000);
        var watch = await AddWatch(store);
        using var cancellation = new CancellationTokenSource();
        store.OnSaveLastBlock = block =>
        {
            if (block == head)
                cancellation.Cancel();
        };

        await loop.RunAsync(
            group,
            _ => Task.FromResult<IReadOnlyList<VaultAsset>>([watch]),
            cancellation.Token);

        Assert.Single(processor.ReconciledWatches);
        Assert.Equal(head, await store.GetLastBlock(Chain.Key, CheckpointKey(), Chain.NetworkId.ToString(CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task SavesScanCheckpointAndTransferEvidenceBeforeResumingAfterFailure()
    {
        var client = new ChainSimulator { Head = 200, HeadHash = "head-200" };
        var store = new InMemoryVaultAssetStore();
        var (firstLoop, _, _, group) = CreateLoop(client, store, maxLookback: 500);
        var watch = await AddWatch(store);
        client.AddIncoming(new IncomingTransfer(
            12,
            watch.Address,
            AssetId.Native,
            "0x" + new string('a', 64),
            Value: BigInteger.One));

        using var firstCancellation = new CancellationTokenSource();
        var scanCalls = 0;
        client.Failure = operation =>
        {
            if (operation != "ScanIncoming" || Interlocked.Increment(ref scanCalls) != 3)
                return null;

            firstCancellation.Cancel();
            return new ChainRpcException("rate limited", 429, transient: true);
        };

        await firstLoop.RunAsync(
            group,
            _ => Task.FromResult<IReadOnlyList<VaultAsset>>([watch]),
            firstCancellation.Token);

        Assert.Equal(60, await store.GetLastBlock(
            Chain.Key, CheckpointKey(), Chain.NetworkId.ToString(CultureInfo.InvariantCulture)));
        var pending = await store.GetPendingScanTransfers(
            Chain.Key, CheckpointKey(), Chain.NetworkId.ToString(CultureInfo.InvariantCulture));
        Assert.Contains(pending, transfer => transfer.BlockNumber == 12);

        client.Failure = null;
        var (secondLoop, reconciler, _, _) = CreateLoop(client, store, maxLookback: 500);
        using var secondCancellation = new CancellationTokenSource();
        store.OnSaveLastBlock = block =>
        {
            if (block == 200)
                secondCancellation.Cancel();
        };

        await secondLoop.RunAsync(
            group,
            _ => Task.FromResult<IReadOnlyList<VaultAsset>>([watch]),
            secondCancellation.Token);

        Assert.Equal(
            [(1L, 30L), (31L, 60L), (61L, 90L), (91L, 120L), (121L, 150L), (151L, 180L), (181L, 200L)],
            client.IncomingScanRanges);
        Assert.Contains(
            Assert.Single(reconciler.ReconciledWork).IncomingTransfers!,
            transfer => transfer.BlockNumber == 12);
        Assert.Empty(await store.GetPendingScanTransfers(
            Chain.Key, CheckpointKey(), Chain.NetworkId.ToString(CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task LowerHeadMakesAllWatchesDueForReconciliation()
    {
        var client = new ChainSimulator { Head = 3, HeadHash = "head-3" };
        var store = new InMemoryVaultAssetStore();
        await store.SaveLastBlock(Chain.Key, CheckpointKey(), Chain.NetworkId.ToString(CultureInfo.InvariantCulture), 15);
        var (loop, processor, _, group) = CreateLoop(client, store);
        var watch = await AddWatch(store);
        using var cancellation = new CancellationTokenSource();
        store.OnSaveLastBlock = block =>
        {
            if (block == 3)
                cancellation.Cancel();
        };

        await loop.RunAsync(
            group,
            _ => Task.FromResult<IReadOnlyList<VaultAsset>>([watch]),
            cancellation.Token);

        var work = Assert.Single(processor.ReconciledWork);
        Assert.Equal(3, await store.GetLastBlock(Chain.Key, CheckpointKey(), Chain.NetworkId.ToString(CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task IncomingTokenTransferIsMarkedForReconciliationEvenWhenWatchIsNotDue()
    {
        var token = AssetId.FungibleToken("0x3333333333333333333333333333333333333333", EvmAddressCodec.Instance);
        var client = new ChainSimulator { Head = 101, HeadHash = "head-101" };
        client.SetBlockHash(101, "hash-101");
        client.AddIncoming(new IncomingTransfer(101, "0x1111111111111111111111111111111111111111", token));
        var store = new InMemoryVaultAssetStore();
        await store.SaveLastBlock(
            Chain.Key, CheckpointKey(), Chain.NetworkId.ToString(CultureInfo.InvariantCulture), 100, TestContext.Current.CancellationToken);
        var (loop, processor, _, group) = CreateLoop(client, store);
        var watch = await AddWatch(store, token);
        using var cancellation = new CancellationTokenSource();
        store.OnSaveLastBlock = block =>
        {
            if (block == 101)
                cancellation.Cancel();
        };

        await loop.RunAsync(
            group,
            _ => Task.FromResult<IReadOnlyList<VaultAsset>>([watch]),
            cancellation.Token);

        var work = Assert.Single(processor.ReconciledWork);
        Assert.NotEmpty(work.IncomingTransfers!);
    }

    [Fact]
    public async Task ScanStartsAfterTheLowestBalanceFloorAmongScannedWatches()
    {
        var client = new ChainSimulator { Head = 110, HeadHash = "head-110" };
        var store = new InMemoryVaultAssetStore();
        await store.SaveLastBlock(
            Chain.Key, CheckpointKey(), Chain.NetworkId.ToString(CultureInfo.InvariantCulture), 80, TestContext.Current.CancellationToken);
        var (loop, _, _, group) = CreateLoop(client, store, maxLookback: 100);
        var watches = new[]
        {
            CreateWatch(1, "0x1111111111111111111111111111111111111111", AssetId.NativeKey, balanceBlock: 100),
            CreateWatch(2, "0x2222222222222222222222222222222222222222",
                AssetId.FungibleToken("0x3333333333333333333333333333333333333333", EvmAddressCodec.Instance).Key,
                balanceBlock: 90)
        };
        using var cancellation = new CancellationTokenSource();
        store.OnSaveLastBlock = block =>
        {
            if (block == 110)
                cancellation.Cancel();
        };

        await loop.RunAsync(group, _ => Task.FromResult<IReadOnlyList<VaultAsset>>(watches), cancellation.Token);

        Assert.Equal([(91L, 110L)], client.IncomingScanRanges);
    }

    [Fact]
    public async Task MaxLookbackSkipsBlocksOlderThanTheConfiguredWindow()
    {
        var client = new ChainSimulator { Head = 1000, HeadHash = "head-1000" };
        var store = new InMemoryVaultAssetStore();
        await store.SaveLastBlock(
            Chain.Key, CheckpointKey(), Chain.NetworkId.ToString(CultureInfo.InvariantCulture), 500);
        var (loop, _, _, group) = CreateLoop(client, store, maxLookback: 250);
        var watch = CreateWatch(1, "0x1111111111111111111111111111111111111111", balanceBlock: 1);
        using var cancellation = new CancellationTokenSource();
        store.OnSaveLastBlock = block =>
        {
            if (block == 1000)
                cancellation.Cancel();
        };

        await loop.RunAsync(group, _ => Task.FromResult<IReadOnlyList<VaultAsset>>([watch]), cancellation.Token);

        Assert.Equal((750L, 779L), client.IncomingScanRanges[0]);
        Assert.Equal((990L, 1000L), client.IncomingScanRanges[^1]);
        Assert.All(client.IncomingScanRanges, range => Assert.True(range.From >= 750));
    }

    [Fact]
    public async Task ZeroMaxLookbackScansOnlyTheLatestBlock()
    {
        var client = new ChainSimulator { Head = 100, HeadHash = "head-100" };
        var store = new InMemoryVaultAssetStore();
        await store.SaveLastBlock(
            Chain.Key, CheckpointKey(), Chain.NetworkId.ToString(CultureInfo.InvariantCulture), 50);
        var (loop, _, _, group) = CreateLoop(client, store, maxLookback: 0);
        var watch = CreateWatch(1, "0x1111111111111111111111111111111111111111", balanceBlock: 1);
        using var cancellation = new CancellationTokenSource();
        store.OnSaveLastBlock = block =>
        {
            if (block == 100)
                cancellation.Cancel();
        };

        await loop.RunAsync(group, _ => Task.FromResult<IReadOnlyList<VaultAsset>>([watch]), cancellation.Token);

        Assert.Equal([(100L, 100L)], client.IncomingScanRanges);
    }

    [Fact]
    public async Task BalanceHistoryNativeOnlyGroupsSkipBlockDownloads()
    {
        var client = new ChainSimulator { Head = 100, HeadHash = "head-100" };
        client.Capabilities = new ChainCapabilities(
            new Probabilistic(1), NativeDepositDiscovery.BalanceHistory);
        var store = new InMemoryVaultAssetStore();
        var (loop, _, _, group) = CreateLoop(client, store);
        var watch = CreateWatch(1, "0x1111111111111111111111111111111111111111");
        using var cancellation = new CancellationTokenSource();
        store.OnSaveLastBlock = block =>
        {
            if (block == 100)
                cancellation.Cancel();
        };

        await loop.RunAsync(group, _ => Task.FromResult<IReadOnlyList<VaultAsset>>([watch]), cancellation.Token);

        Assert.Empty(client.IncomingScanRanges);
    }

    [Fact]
    public async Task BalanceHistoryNativeWatchesAreAlwaysDueAndBoundedByTier()
    {
        var client = new ChainSimulator { Head = 100, HeadHash = "head-100" };
        client.Capabilities = new ChainCapabilities(
            new Probabilistic(1), NativeDepositDiscovery.BalanceHistory);
        var store = new InMemoryVaultAssetStore();
        var (loop, reconciler, _, group) = CreateLoop(client, store, maxWatchesPerGroup: 1);
        var grace = CreateWatch(
            1, "0x1111111111111111111111111111111111111111", tier: VaultAssetTier.Grace, balanceBlock: 99);
        var dormant = CreateWatch(
            2, "0x2222222222222222222222222222222222222222", tier: VaultAssetTier.Dormant, balanceBlock: 99);
        grace.NextLifecycleCheckAt = DateTimeOffset.UtcNow.AddDays(1);
        dormant.NextLifecycleCheckAt = DateTimeOffset.UtcNow.AddDays(1);
        using var cancellation = new CancellationTokenSource();
        store.OnSaveLastBlock = block =>
        {
            if (block == 100)
                cancellation.Cancel();
        };

        await loop.RunAsync(
            group, _ => Task.FromResult<IReadOnlyList<VaultAsset>>([grace, dormant]), cancellation.Token);

        var work = Assert.Single(reconciler.ReconciledWork);
        Assert.Same(grace, work.VaultAsset);
        Assert.Empty(work.IncomingTransfers!);
        Assert.Empty(client.IncomingScanRanges);
    }

    [Fact]
    public async Task ActiveTokenPollEligibilityComesFromPersistedBalanceBlock()
    {
        var options = Options();
        var client = new ChainSimulator { Head = 100, HeadHash = "head-100" };
        var token = AssetId.FungibleToken("0x3333333333333333333333333333333333333333", EvmAddressCodec.Instance);
        var store = new InMemoryVaultAssetStore();
        await store.SaveLastBlock(
            Chain.Key, CheckpointKey(), Chain.NetworkId.ToString(CultureInfo.InvariantCulture), 100, TestContext.Current.CancellationToken);
        var (loop, reconciler, _, group) = CreateLoop(client, store, options);
        var watch = CreateWatch(
            1,
            "0x1111111111111111111111111111111111111111",
            token.Key,
            balanceBlock: 100 - options.TokenSafetyPollBlocks + 1);
        watch.NextLifecycleCheckAt = DateTimeOffset.UtcNow.AddDays(1);
        using var cancellation = new CancellationTokenSource();
        store.OnSaveLastBlock = block =>
        {
            if (block == 100)
            {
                client.Head = 101;
                client.HeadHash = "head-101";
                client.SetBlockHash(101, "head-101");
            }
            else if (block == 101)
                cancellation.Cancel();
        };

        await loop.RunAsync(
            group, _ => Task.FromResult<IReadOnlyList<VaultAsset>>([watch]), cancellation.Token);

        var work = Assert.Single(reconciler.ReconciledWork);
        Assert.Same(watch, work.VaultAsset);
    }

    private static async Task<VaultAsset> AddWatch(InMemoryVaultAssetStore store, AssetId? asset = null)
    {
        await store.EnsureVaultAssets(
            "store", "invoice", Chain.Key, "0x1111111111111111111111111111111111111111",
            [asset ?? AssetId.Native], DateTimeOffset.UtcNow.AddDays(1), null);
        return Assert.Single(await store.GetVaultAssets("store", "invoice", Chain.Key));
    }

    private static VaultAsset CreateWatch(
        long id,
        string address,
        string asset = AssetId.NativeKey,
        VaultAssetTier tier = VaultAssetTier.Active,
        long balanceBlock = 0) =>
        new()
        {
            Id = id,
            VaultId = id,
            Address = address,
            ChainKey = Chain.Key,
            Asset = asset,
            Tier = tier,
            BalanceBlock = balanceBlock
        };

    [Fact]
    public async Task ThrottlingPrioritizesActiveWatchesBeforeGrace()
    {
        var client = new ChainSimulator { Head = 10, HeadHash = "head-10" };
        var store = new InMemoryVaultAssetStore();
        var (loop, reconciler, _, group) = CreateLoop(client, store, maxWatchesPerGroup: 2);
        var watches = new[]
        {
            CreateWatch(1, "0x1111111111111111111111111111111111111111", tier: VaultAssetTier.Grace, balanceBlock: 1),
            CreateWatch(2, "0x2222222222222222222222222222222222222222", tier: VaultAssetTier.Active, balanceBlock: 5),
            CreateWatch(3, "0x3333333333333333333333333333333333333333", tier: VaultAssetTier.Active, balanceBlock: 2),
            CreateWatch(4, "0x4444444444444444444444444444444444444444", tier: VaultAssetTier.Closed, balanceBlock: 1)
        };
        using var cancellation = new CancellationTokenSource();
        store.OnSaveLastBlock = block =>
        {
            if (block == 10)
                cancellation.Cancel();
        };

        await loop.RunAsync(group, _ => Task.FromResult<IReadOnlyList<VaultAsset>>(watches), cancellation.Token);

        Assert.Equal([3L, 2L], reconciler.ReconciledWatches.Select(watch => watch.Id));
    }

    private static (WatchGroupLoop Loop, CapturingReconciler Reconciler, ChainStoreContext Context, WatchGroupDefinition Group)
        CreateLoop(
            ChainSimulator client,
            InMemoryVaultAssetStore store,
            ChainOptions? options = null,
            int maxWatchesPerGroup = 100,
            int maxLookback = 0)
    {
        options ??= Options();
        var chainOptions = new ChainOptionsRegistry([options]);
        var reconciler = new CapturingReconciler();
        var registry = ChainRegistry.From(new ConfigurationBuilder().Build());
        var loop = new WatchGroupLoop(
            store,
            registry,
            new ChainFamilyRegistry([new SimulatedEvmFamily(client)]),
            chainOptions,
            new TestAssetCatalog(),
            reconciler,
            new MultiChainPaymentsOptions { MaxWatchesPerGroup = maxWatchesPerGroup },
            new ChainWatchStatus(),
            new FakeTimeProvider(DateTimeOffset.Parse("2026-10-30T00:00:00Z")),
            NullLogger<WatchGroupLoop>.Instance);
        var context = new ChainStoreContext(
            "store", Chain, "0x1111111111111111111111111111111111111111", Factory, RpcUrl);
        var key = $"{Chain.Key.Value}|{Chain.NetworkId.ToString(CultureInfo.InvariantCulture)}|{RpcUrl.AbsoluteUri}";
        var group = new WatchGroupDefinition(
            Chain.Key, key, Chain.NetworkId.ToString(CultureInfo.InvariantCulture), RpcUrl,
            new HashSet<string>(["store"], StringComparer.Ordinal), MaxLookback: maxLookback);
        return (loop, reconciler, context, group);
    }

    private static ChainOptions Options()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BTCPAY_MCPAY_ETHEREUM_FACTORY"] = Factory,
            ["BTCPAY_MCPAY_ETHEREUM_INIT_CODE_HASH"] = InitCodeHash
        }).Build();
        return ChainOptions.From(configuration, Chain);
    }

    private static string CheckpointKey() => RpcUrl.AbsoluteUri;

    private sealed class TestAssetCatalog : IAssetCatalog
    {
        public AssetDescriptor? Find(ChainKey chainKey, AssetId asset) =>
            chainKey == Chain.Key
                ? new AssetDescriptor(
                    chainKey,
                    asset,
                    asset.IsNative ? Chain.Native.Code : "TEST",
                    asset.IsNative ? Chain.Native.Name : "Test token",
                    asset.IsNative ? Chain.Native.Symbol : "TEST",
                    Chain.PaymentMethodIdFor(asset.IsNative ? Chain.Native.Code : "TEST"),
                    asset.IsNative ? Chain.Native.InvoiceDivisibility : 18,
                    asset.IsNative ? Chain.Native.Decimals : 18,
                    null)
                : null;
    }

    private sealed class CapturingReconciler : IBalanceReconciler
    {
        public IReadOnlyList<VaultAsset> ReconciledWatches { get; private set; } = [];
        public IReadOnlyList<WatchWork> ReconciledWork { get; private set; } = [];
        public Task<long?> Reconcile(
            IChainClient client,
            HeadInfo head,
            IReadOnlyList<WatchWork> work,
            DateTimeOffset now,
            CancellationToken ct = default,
            long? minimumPosition = null)
        {
            ReconciledWork = work;
            ReconciledWatches = work.Select(item => item.VaultAsset).ToList();
            foreach (var item in work)
                item.VaultAsset.BalanceBlock = head.Number;
            return Task.FromResult<long?>(work.Count > 0 ? head.Number : null);
        }
    }
}
