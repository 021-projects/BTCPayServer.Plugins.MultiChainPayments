using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Data;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MultiChainPayments.Tests.TestDoubles;
using Newtonsoft.Json;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class TokenCatalogTests
{
    private const string Svg = "<svg xmlns=\"http://www.w3.org/2000/svg\"><path d=\"M0 0\"/></svg>";

    [Fact]
    public async Task LoadNormalizesFieldsAndSkipsDuplicateCodesAndContracts()
    {
        var first = Token("  usd1 ", "0x1111111111111111111111111111111111111111");
        first.Name = "  First token ";
        first.Symbol = " $1 ";
        first.SmartContractAddress = " 0x1111111111111111111111111111111111111111 ";
        var duplicateCode = Token("USD1", "0x2222222222222222222222222222222222222222");
        var duplicateContract = Token("OTHER", "0x1111111111111111111111111111111111111111");
        var store = new FakeFungibleTokenStore(
        [
            ToEntity(first),
            ToEntity(duplicateCode),
            ToEntity(duplicateContract)
        ]);
        var catalog = CreateCatalog(store);

        var result = await catalog.Load();

        var token = Assert.Single(result.Tokens);
        Assert.Equal("USD1", token.Code);
        Assert.Equal("First token", token.Name);
        Assert.Equal("$1", token.Symbol);
        Assert.Equal("0x1111111111111111111111111111111111111111",
            Assert.Single(token.Addresses).SmartContractAddress);
        Assert.Equal(2, catalog.LoadWarnings.Length);
    }

    [Fact]
    public async Task SavePersistsTheConfiguredChainKey()
    {
        var store = new FakeFungibleTokenStore();
        var catalog = CreateCatalog(store);

        await catalog.Save(new FungibleTokenCatalogData
        {
            Tokens = [CatalogToken("USD1", "0x1111111111111111111111111111111111111111")]
        });

        Assert.Equal(1, store.Replacements);
        Assert.Equal(new ChainKey("ethereum"), Assert.Single(Assert.Single(store.Tokens).ChainMeta).ChainKey);
    }

    [Fact]
    public async Task DisabledOnlyChainRowsAreDisplayedAndPreserved()
    {
        var token = Token("USD1", "0x1111111111111111111111111111111111111111");
        var store = new FakeFungibleTokenStore([ToEntity(token, chainKey: "bsc")]);
        var registry = ChainRegistry.From(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BTCPAY_MCPAY_CHAINS"] = "ethereum"
            })
            .Build());
        var catalog = CreateCatalog(store, registry);

        var result = await catalog.Load();

        var catalogToken = Assert.Single(result.Tokens);
        Assert.Equal("USD1", catalogToken.Code);
        var address = Assert.Single(catalogToken.Addresses);
        Assert.Equal("bsc", address.ChainKey);
        Assert.Empty(catalog.GetTokens());

        await catalog.Save(result);

        var savedToken = Assert.Single(store.Tokens);
        var savedAddress = Assert.Single(savedToken.ChainMeta);
        Assert.Equal(new ChainKey("bsc"), savedAddress.ChainKey);
        Assert.Equal("0x1111111111111111111111111111111111111111", savedAddress.SmartContractAddress);
    }

    [Fact]
    public async Task LoadKeepsTokenWhenAnotherChainIsDisabled()
    {
        var token = ToEntity(Token("USD1", "0x1111111111111111111111111111111111111111"));
        token.ChainMeta.Add(new FungibleTokenChainMeta
        {
            ChainKey = new ChainKey("bsc"),
            SmartContractAddress = "0x2222222222222222222222222222222222222222",
            Divisibility = 18
        });
        var store = new FakeFungibleTokenStore([token]);
        var registry = ChainRegistry.From(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BTCPAY_MCPAY_CHAINS"] = "ethereum"
            })
            .Build());
        var catalog = new FungibleTokenCatalog(
            store, registry, NullLogger<FungibleTokenCatalog>.Instance);

        var result = await catalog.Load();

        var catalogToken = Assert.Single(result.Tokens);
        Assert.Equal("USD1", catalogToken.Code);
        Assert.Equal(2, catalogToken.Addresses.Count);
        Assert.Single(catalog.GetTokens());
    }

    [Fact]
    public async Task NetworkIdChangesDoNotOrphanTokenAddresses()
    {
        var store = new FakeFungibleTokenStore(
        [
            ToEntity(Token("USD1", "0x1111111111111111111111111111111111111111"))
        ]);
        var sepoliaRegistry = ChainRegistry.From(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BTCPAY_MCPAY_ETHEREUM_NETWORK_ID"] = "11155111"
            })
            .Build());
        var mainnetRegistry = ChainRegistry.From(new ConfigurationBuilder().Build());

        var sepoliaCatalog = CreateCatalog(store, sepoliaRegistry);
        Assert.Single((await sepoliaCatalog.Load()).Tokens);
        var mainnetCatalog = CreateCatalog(store, mainnetRegistry);
        var mainnetToken = Assert.Single((await mainnetCatalog.Load()).Tokens);

        Assert.Equal("ethereum", Assert.Single(mainnetToken.Addresses).ChainKey);
        Assert.Single(mainnetCatalog.GetTokens());
    }

    [Fact]
    public async Task OneTokenCanBeAssociatedWithMultipleChains()
    {
        var store = new FakeFungibleTokenStore();
        var catalog = CreateCatalog(store);
        var token = new FungibleTokenCatalogEntry
        {
            Name = "Token",
            Code = "USD1",
            Symbol = "$1",
            Divisibility = 6,
            SvgIcon = Svg,
            Addresses =
            [
                new FungibleTokenAddressConfiguration
                {
                    ChainKey = "ethereum",
                    SmartContractAddress = "0x1111111111111111111111111111111111111111",
                    Divisibility = 6
                },
                new FungibleTokenAddressConfiguration
                {
                    ChainKey = "bsc",
                    SmartContractAddress = "0x2222222222222222222222222222222222222222",
                    Divisibility = 18
                }
            ]
        };

        await catalog.Save(new FungibleTokenCatalogData { Tokens = [token] });

        var storedToken = Assert.Single(store.Tokens);
        Assert.Equal(2, storedToken.ChainMeta.Count);
        Assert.Equal([6, 18], storedToken.ChainMeta.Select(meta => meta.Divisibility).Order().ToArray());
        Assert.Equal(2, catalog.GetTokens().Length);
        var loadedToken = Assert.Single((await catalog.Load()).Tokens);
        Assert.Equal(2, loadedToken.Addresses.Count);
        Assert.Equal([6, 18], loadedToken.Addresses.Select(address => address.Divisibility).Order().ToArray());
    }

    [Theory]
    [InlineData("ETH")]
    [InlineData("")]
    [InlineData("BAD CODE")]
    [InlineData("TOO-LONG-CODE")]
    public void NormalizationRejectsReservedOrInvalidCodes(string code)
    {
        var token = Token(code, "0x1111111111111111111111111111111111111111");
        var registry = ChainRegistry.From(new ConfigurationBuilder().Build());

        Assert.False(FungibleTokenCatalog.TryNormalize(token, registry, out _));
    }

    private static FungibleTokenCatalog CreateCatalog(
        IFungibleTokenStore store,
        ChainRegistry? registry = null) =>
        new(store, registry ?? ChainRegistry.From(new ConfigurationBuilder().Build()),
            NullLogger<FungibleTokenCatalog>.Instance);

    private static FungibleToken ToEntity(FungibleTokenConfiguration token, string chainKey = "ethereum") => new()
    {
        Name = token.Name,
        Code = token.Code,
        Symbol = token.Symbol,
        Divisibility = token.Divisibility,
        ChainMeta =
        [
            new FungibleTokenChainMeta
            {
                ChainKey = new ChainKey(chainKey),
                SmartContractAddress = token.SmartContractAddress,
                Divisibility = token.Divisibility
            }
        ],
        SvgIcon = token.SvgIcon,
    };

    private static FungibleTokenConfiguration Token(string code, string address) => new()
    {
        ChainKey = "ethereum",
        SmartContractAddress = address,
        Name = "Token",
        Code = code,
        Symbol = code,
        Divisibility = 6,
        InvoiceDivisibility = 6,
        SvgIcon = Svg
    };

    private static FungibleTokenCatalogEntry CatalogToken(string code, string address) => new()
    {
        Name = "Token",
        Code = code,
        Symbol = code,
        Divisibility = 6,
        SvgIcon = Svg,
        Addresses =
        [
            new FungibleTokenAddressConfiguration
            {
                ChainKey = "ethereum",
                SmartContractAddress = address,
                Divisibility = 6
            }
        ]
    };
}
