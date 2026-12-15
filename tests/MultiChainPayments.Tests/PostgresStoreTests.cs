using System.Numerics;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Evm;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class PostgresStoreTests
{
    [Fact]
    public async Task RealPostgresMigrationsAndStoresPreserveConcurrencyAndOwnershipInvariants()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine")
            .WithDatabase("multichainpayments_tests")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .Build();
        await postgres.StartAsync(ct);

        var options = new DbContextOptionsBuilder<MultiChainPaymentsDbContext>()
            .UseNpgsql(postgres.GetConnectionString())
            .Options;
        var factory = new TestContextFactory(options);
        var retryingOptions = new DbContextOptionsBuilder<MultiChainPaymentsDbContext>()
            .UseNpgsql(postgres.GetConnectionString(), npgsql => npgsql.EnableRetryOnFailure())
            .Options;
        var retryingAllocations = new EfVaultStore(new TestContextFactory(retryingOptions));
        var retryingWatches = new EfVaultAssetStore(new TestContextFactory(retryingOptions));
        var now = DateTimeOffset.UtcNow;
        var allocations = new EfVaultStore(factory);
        var watches = new EfVaultAssetStore(factory);
        var endpoints = new EfStoreEndpointStore(factory);
        var fungibleTokens = new EfFungibleTokenStore(factory, NullLogger<EfFungibleTokenStore>.Instance);
        var chain = new ChainKey("ethereum");
        const string storeId = "store";
        const string wallet = "wallet-a";
        const string factoryAddress = "factory-a";
        const string address = "deposit-address";

        Assert.Empty(await fungibleTokens.GetAll());
        await using (var context = await factory.CreateDbContextAsync(ct))
            await context.Database.MigrateAsync(ct);

        await fungibleTokens.ReplaceAll(
        [
            new FungibleToken
            {
                Name = "Test token",
                Code = "TST",
                Symbol = "T",
                SvgIcon = "<svg />",
                Divisibility = 6,
                ChainMeta =
                [
                    new FungibleTokenChainMeta
                    {
                        ChainKey = chain,
                        SmartContractAddress = "0x1111111111111111111111111111111111111111",
                        Divisibility = 18
                    }
                ]
            }
        ]);
        var storedToken = Assert.Single(await fungibleTokens.GetAll());
        Assert.Equal(chain, Assert.Single(storedToken.ChainMeta).ChainKey);
        Assert.Equal(18, Assert.Single(storedToken.ChainMeta).Divisibility);

        await retryingAllocations.UpsertScope(new VaultScope
        {
            StoreId = storeId,
            ChainKey = chain,
            Wallet = wallet,
            Factory = factoryAddress,
            NextIndex = 0,
            UpdatedAt = now
        }, ct);

        var firstAllocations = await Task.WhenAll(Enumerable.Range(0, 50)
            .Select(index => allocations.GetOrCreateVault(
                storeId,
                $"concurrent-invoice-{index}",
                chain,
                wallet,
                factoryAddress,
                allocatedIndex => new Vault
                {
                    StoreId = storeId,
                    InvoiceId = $"concurrent-invoice-{index}",
                    ChainKey = chain,
                    Wallet = wallet,
                    Factory = factoryAddress,
                    Idx = allocatedIndex,
                    Address = $"concurrent-address-{allocatedIndex}",
                    CreatedAt = now
                },
                ct)));
        Assert.All(firstAllocations, value => Assert.NotNull(value));
        Assert.Equal(Enumerable.Range(0, 50).Select(value => (long)value).Order(),
            firstAllocations.Select(value => value!.Idx).Order());
        var allocation = firstAllocations[0]!;
        Assert.Equal(50, (await allocations.GetScope(storeId, chain, ct))!.NextIndex);

        Assert.Null(await allocations.GetOrCreateVault(
            storeId,
            "stale-factory-invoice",
            chain,
            wallet,
            "factory-b",
            index => new Vault
            {
                StoreId = storeId,
                InvoiceId = "stale-factory-invoice",
                ChainKey = chain,
                Wallet = wallet,
                Factory = "factory-b",
                Idx = index,
                Address = $"stale-factory-address-{index}",
                CreatedAt = now
            },
            ct));
        Assert.Equal(50, (await allocations.GetScope(storeId, chain, ct))!.NextIndex);

        var concurrentAllocations = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => retryingAllocations.GetOrCreateVault(
                storeId,
                "concurrent-invoice",
                chain,
                wallet,
                factoryAddress,
                index => new Vault
                {
                    StoreId = storeId,
                    InvoiceId = "concurrent-invoice",
                    ChainKey = chain,
                    Wallet = wallet,
                    Factory = factoryAddress,
                    Idx = index,
                    Address = $"concurrent-address-{index}",
                    CreatedAt = now
                },
                ct)));
        Assert.All(concurrentAllocations, value => Assert.NotNull(value));
        Assert.All(concurrentAllocations, value => Assert.Equal(50, value!.Idx));
        Assert.Equal(51, (await allocations.GetScope(storeId, chain, ct))!.NextIndex);

        var idempotent = await allocations.GetOrCreateVault(
            storeId, "concurrent-invoice", chain, wallet, factoryAddress,
            _ => throw new InvalidOperationException("An existing allocation must be reused."), ct);
        Assert.Equal(concurrentAllocations[0]!.Address, idempotent!.Address);
        await Assert.ThrowsAsync<InvalidOperationException>(() => allocations.GetOrCreateVault(
            storeId, "invoice-index-collision", chain, wallet, factoryAddress,
            _ => new Vault
            {
                StoreId = storeId, InvoiceId = "invoice-index-collision", ChainKey = chain,
                Wallet = wallet, Factory = factoryAddress, Idx = 0,
                Address = "other-address", CreatedAt = now
            }, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => allocations.GetOrCreateVault(
            storeId, "invoice-address-collision", chain, wallet, factoryAddress,
            index => new Vault
            {
                StoreId = storeId, InvoiceId = "invoice-address-collision", ChainKey = chain,
                Wallet = wallet, Factory = factoryAddress, Idx = index,
                Address = allocation.Address, CreatedAt = now
            }, ct));

        await allocations.UpsertScope(new VaultScope
        {
            StoreId = storeId, ChainKey = chain, Wallet = wallet,
            Factory = factoryAddress, NextIndex = 2, UpdatedAt = now.AddMinutes(1)
        }, ct);
        Assert.Equal(51, (await allocations.GetScope(storeId, chain, ct))!.NextIndex);
        await allocations.UpsertScope(new VaultScope
        {
            StoreId = storeId, ChainKey = chain, Wallet = "wallet-b",
            Factory = factoryAddress, NextIndex = 5, UpdatedAt = now.AddMinutes(2)
        }, ct);
        Assert.Equal(5, (await allocations.GetScope(storeId, chain, ct))!.NextIndex);
        await allocations.UpsertScope(new VaultScope
        {
            StoreId = storeId, ChainKey = chain, Wallet = "wallet-b",
            Factory = "factory-b", NextIndex = 3, UpdatedAt = now.AddMinutes(3)
        }, ct);
        Assert.Equal(3, (await allocations.GetScope(storeId, chain, ct))!.NextIndex);
        Assert.False(await allocations.IsScopeAssignedToAnotherStore(
            storeId, chain, wallet, factoryAddress, ct));
        Assert.True(await allocations.IsScopeAssignedToAnotherStore(
            "other-store", chain, wallet, factoryAddress, ct));
        await Assert.ThrowsAsync<VaultScopeConflictException>(() => retryingAllocations.UpsertScope(new VaultScope
        {
            StoreId = "other-store",
            ChainKey = chain,
            Wallet = wallet,
            Factory = factoryAddress,
            NextIndex = 0
        }, ct));

        await allocations.UpsertScope(new VaultScope
        {
            StoreId = storeId, ChainKey = new ChainKey("another-chain"),
            Wallet = wallet, Factory = factoryAddress, NextIndex = 1
        }, ct);
        var otherChain = new ChainKey("another-chain");
        var sameAddressOtherChain = await allocations.GetOrCreateVault(
            storeId, "invoice-1", otherChain, wallet, factoryAddress,
            index => new Vault
            {
                StoreId = storeId, InvoiceId = "invoice-1", ChainKey = otherChain,
                Wallet = wallet, Factory = factoryAddress, Idx = index, Address = address, CreatedAt = now
            }, ct);
        Assert.Equal(address, sameAddressOtherChain.Address);

        var expiresAt = now.AddDays(1);
        var assets = new[]
        {
            AssetId.Native,
            AssetId.FungibleToken("0x3333333333333333333333333333333333333333", EvmAddressCodec.Instance)
        };
        await watches.EnsureVaultAssets(
            storeId, allocation.InvoiceId!, chain, allocation.Address, assets, expiresAt, null, ct);
        await watches.EnsureVaultAssets(
            storeId, allocation.InvoiceId!, chain, allocation.Address, assets, expiresAt.AddDays(1), null, ct);
        var bootstrap = Assert.Single(await allocations.GetBootstrapVaults(
            [storeId], [allocation.InvoiceId!], ct));
        Assert.Equal(allocation.Address, bootstrap.Address);
        Assert.Equal(assets.Select(asset => asset.Key).Order(), bootstrap.Assets.Order());
        await Assert.ThrowsAsync<InvalidOperationException>(() => watches.EnsureVaultAssets(
            "foreign-store", "foreign-invoice", chain, address, assets,
            expiresAt.AddDays(10), null, ct));

        var ownWatches = await watches.GetVaultAssets(storeId, allocation.InvoiceId, chain, ct);
        Assert.Equal(2, ownWatches.Count);
        var ownWatch = ownWatches.Single(watch => watch.Asset == AssetId.NativeKey);
        var staleLifecycle = (await watches.GetVaultAssets(storeId, allocation.InvoiceId, chain, ct))
            .Single(watch => watch.Asset == AssetId.NativeKey);
        Assert.True(Math.Abs((expiresAt.AddDays(1) - ownWatch.ExpiresAt).Ticks) <= 10);
        Assert.Empty(await watches.GetVaultAssets("foreign-store", "foreign-invoice", chain, ct));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            watches.Save(new VaultAsset { Id = long.MaxValue }, ct));
        ownWatch.LastObservedBalance = 123;
        ownWatch.PaymentCount = 2;
        await retryingWatches.SaveReconciliationStateMany([ownWatch], ct);
        staleLifecycle.Tier = VaultAssetTier.Grace;
        staleLifecycle.NextLifecycleCheckAt = now.AddDays(1);
        await watches.SaveLifecycle(staleLifecycle, ct);
        var updatedByBothOwners = (await watches.GetVaultAssets(storeId, allocation.InvoiceId, chain, ct))
            .Single(watch => watch.Asset == AssetId.NativeKey);
        Assert.Equal(new BigInteger(123), updatedByBothOwners.LastObservedBalance);
        Assert.Equal(2, updatedByBothOwners.PaymentCount);
        Assert.Equal(VaultAssetTier.Grace, updatedByBothOwners.Tier);

        await watches.SaveLastBlock(chain, "server", "network", 200, ct);
        await watches.SaveLastBlock(chain, "server", "network", 100, ct);
        Assert.Equal(200, await watches.GetLastBlock(chain, "server", "network", ct));
        await watches.RewindLastBlock(chain, "server", "network", 100, ct);
        Assert.Equal(100, await watches.GetLastBlock(chain, "server", "network", ct));

        await using (var context = await factory.CreateDbContextAsync(ct))
        {
            await Assert.ThrowsAsync<PostgresException>(() =>
                context.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE multichainpayments.vault_asset SET observed_balance = {-BigInteger.One} WHERE vault_id = {ownWatch.VaultId}", ct));
            await Assert.ThrowsAsync<PostgresException>(() =>
                context.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE multichainpayments.vault_asset SET tier = {"Unknown"} WHERE vault_id = {ownWatch.VaultId}", ct));
            await Assert.ThrowsAsync<PostgresException>(() =>
                context.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE multichainpayments.vault_asset SET close_reason = {"Unknown"} WHERE vault_id = {ownWatch.VaultId}", ct));
        }

        foreach (var watch in ownWatches)
        {
            watch.Tier = VaultAssetTier.Closed;
            watch.ClosedAt = now.AddDays(-10);
            watch.CloseReason = CloseReason.Settled;
            await watches.Save(watch, ct);
        }
        Assert.Equal(1, await watches.DeleteClosedVaultAssetsBefore(chain, now.AddDays(-1), ct));

        var secondAllocation = await allocations.GetOrCreateVault(
            storeId, "invoice-2", chain, "wallet-b", "factory-b",
            index => new Vault
            {
                StoreId = storeId, InvoiceId = "invoice-2", ChainKey = chain, Wallet = "wallet-b",
                Factory = "factory-b", Idx = index, Address = "deposit-address-2", CreatedAt = now
            }, ct);
        await watches.EnsureVaultAssets(
            storeId, secondAllocation!.InvoiceId!, chain, secondAllocation.Address,
            [AssetId.Native], expiresAt, null, ct);
        await endpoints.UpsertEndpoint(new StoreEndpoint
        {
            StoreId = storeId, ChainKey = chain, RpcUrl = "https://rpc.example",
            RpcHeaders = "Authorization: Bearer test"
        }, ct);
        Assert.Equal(
            "Authorization: Bearer test",
            (await endpoints.GetEndpoint(storeId, chain, ct))?.RpcHeaders);

        await allocations.DeleteStoreData(storeId, ct);
        Assert.Null(await allocations.GetScope(storeId, chain, ct));
        Assert.Null(await allocations.GetVault(storeId, allocation.InvoiceId, chain, ct));
        Assert.Null(await allocations.GetVault(storeId, secondAllocation.InvoiceId, chain, ct));
        Assert.Empty(await watches.GetOpenVaultAssets(chain, ct));
        Assert.Null(await endpoints.GetEndpoint(storeId, chain, ct));
    }

    private sealed class TestContextFactory(DbContextOptions<MultiChainPaymentsDbContext> options)
        : IDbContextFactory<MultiChainPaymentsDbContext>
    {
        public MultiChainPaymentsDbContext CreateDbContext() => new(options);

        public Task<MultiChainPaymentsDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new MultiChainPaymentsDbContext(options));
    }
}
