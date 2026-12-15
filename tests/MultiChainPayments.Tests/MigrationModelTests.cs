using System.Linq;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class MigrationModelTests
{
    [Fact]
    public void FungibleTokenChainMetadataIsStoredByStableChainKey()
    {
        var options = new DbContextOptionsBuilder<MultiChainPaymentsDbContext>()
            .UseNpgsql("Host=localhost;Database=unused")
            .Options;
        using var context = new MultiChainPaymentsDbContext(options);

        var token = context.Model.FindEntityType(typeof(FungibleToken));
        Assert.NotNull(token);
        Assert.Equal("fungible_token", token!.GetTableName());
        Assert.DoesNotContain(token.GetProperties(), property =>
            property.Name == "RealDivisibility");
        Assert.DoesNotContain(token.GetProperties(), property =>
            property.Name is nameof(FungibleTokenChainMeta.ChainKey) or nameof(FungibleTokenChainMeta.SmartContractAddress));

        var chainMeta = context.Model.FindEntityType(typeof(FungibleTokenChainMeta));
        Assert.NotNull(chainMeta);
        Assert.Equal("fungible_token_chain_meta", chainMeta!.GetTableName());
        Assert.Contains(chainMeta.GetIndexes(), index =>
            index.IsUnique &&
            index.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(FungibleTokenChainMeta.ChainKey), nameof(FungibleTokenChainMeta.SmartContractAddress)]));
        Assert.Contains(chainMeta.GetProperties(), property =>
            property.Name == nameof(FungibleTokenChainMeta.Divisibility));
    }

    [Fact]
    public void LatestMigrationTargetMatchesCurrentModel()
    {
        var options = new DbContextOptionsBuilder<MultiChainPaymentsDbContext>()
            .UseNpgsql("Host=localhost;Database=unused")
            .Options;
        using var context = new MultiChainPaymentsDbContext(options);

        var migrationsAssembly = context.GetService<IMigrationsAssembly>();
        var latest = migrationsAssembly.Migrations.Last();
        var migration = migrationsAssembly.CreateMigration(latest.Value, context.Database.ProviderName!);
        var differ = context.GetService<IMigrationsModelDiffer>();
        var targetModel = context.GetService<IModelRuntimeInitializer>()
            .Initialize(migration.TargetModel, designTime: true);
        var currentModel = context.GetService<IDesignTimeModel>().Model;
        var targetRelationalModel = targetModel.GetRelationalModel();
        var currentRelationalModel = currentModel.GetRelationalModel();
        var operations = differ.GetDifferences(targetRelationalModel, currentRelationalModel);

        Assert.Empty(operations);
    }
}
