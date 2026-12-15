using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Rates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MultiChainPayments.Tests.TestDoubles;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class FungibleTokenCatalogTransferServiceTests
{
    private const string Svg = "<svg xmlns=\"http://www.w3.org/2000/svg\"><path d=\"M0 0\"/></svg>";

    [Fact]
    public async Task ImportJsonAddsValidatedTokensAndExportJsonPreservesThem()
    {
        var (service, store, catalog) = CreateService();
        var token = Token("TST", "0x1111111111111111111111111111111111111111");
        var importJson = JArray.Parse(TransferJson(token));
        ((JObject)importJson[0]!).Add(nameof(FungibleTokenCatalogEntry.Id), 123);

        var result = await service.ImportJsonAsync(
            importJson.ToString(),
            TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.ImportedCount);
        Assert.Equal(1, store.Replacements);
        Assert.Equal(0, Assert.Single(store.Tokens).Id);
        var importedToken = Assert.Single((await catalog.Load()).Tokens);
        Assert.Equal(18, Assert.Single(importedToken.Addresses).Divisibility);
        var exportJson = service.ExportJson([importedToken]);
        var exportEntry = Assert.IsType<JObject>(Assert.Single(JArray.Parse(exportJson)));
        Assert.False(exportEntry.ContainsKey(nameof(FungibleTokenCatalogEntry.Id)));
        var exportAddress = Assert.IsType<JObject>(Assert.Single((JArray)exportEntry[nameof(FungibleTokenCatalogEntry.Addresses)]!));
        Assert.Equal("ethereum", exportAddress[nameof(FungibleTokenTransferAddress.ChainKey)]!.Value<string>());
        Assert.Equal(18, exportAddress[nameof(FungibleTokenTransferAddress.Divisibility)]!.Value<int>());
        Assert.False(exportAddress.ContainsKey("NetworkId"));
        var exported = JsonConvert.DeserializeObject<FungibleTokenCatalogEntry[]>(exportJson);
        Assert.Equal(importedToken.Code, Assert.Single(exported!).Code);
    }

    [Fact]
    public async Task ImportExportPreservesAddressesForDisabledChains()
    {
        var registry = ChainRegistry.From(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BTCPAY_MCPAY_CHAINS"] = "ethereum"
            })
            .Build());
        var (service, store, catalog) = CreateService(registry);
        var token = Token("TST", "0x1111111111111111111111111111111111111111");
        token.Addresses[0].ChainKey = "bsc";

        var result = await service.ImportJsonAsync(
            TransferJson(token),
            TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.Equal(new ChainKey("bsc"), Assert.Single(Assert.Single(store.Tokens).ChainMeta).ChainKey);
        var catalogToken = Assert.Single((await catalog.Load()).Tokens);
        Assert.Empty(catalog.GetTokens());
        var exported = JObject.Parse(JArray.Parse(service.ExportJson([catalogToken]))[0]!.ToString());
        var exportedAddress = Assert.IsType<JObject>(
            Assert.Single((JArray)exported[nameof(FungibleTokenCatalogEntry.Addresses)]!));
        Assert.Equal("bsc", exportedAddress[nameof(FungibleTokenTransferAddress.ChainKey)]!.Value<string>());
    }

    [Fact]
    public async Task ImportAndExportPreserveOptionalDefaultRateRules()
    {
        var (service, _, catalog) = CreateService();
        var token = Token("TST", "0x1111111111111111111111111111111111111111");
        token.DefaultRateRule = "TST_USD = kraken(TST_USD)\nTST_BTC = kraken(TST_BTC)";

        var result = await service.ImportJsonAsync(
            TransferJson(token),
            TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        var importedToken = Assert.Single((await catalog.Load()).Tokens);
        var exported = JsonConvert.DeserializeObject<FungibleTokenCatalogEntry[]>(
            service.ExportJson([importedToken]));
        Assert.Equal(token.DefaultRateRule, Assert.Single(exported!).DefaultRateRule);
    }

    [Fact]
    public async Task ImportJsonUsesDefaultIconWhenSvgIconPropertyIsOmitted()
    {
        var (service, _, catalog) = CreateService();
        var token = JObject.Parse(JArray.Parse(
            TransferJson(Token("TST", "0x1111111111111111111111111111111111111111")))[0]!.ToString());
        token.Remove(nameof(FungibleTokenCatalogEntry.SvgIcon));

        var result = await service.ImportJsonAsync($"[{token}]", TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        var importedToken = Assert.Single((await catalog.Load()).Tokens);
        Assert.Contains("fill=\"#f0c419\"", importedToken.SvgIcon);
    }

    [Fact]
    public async Task ImportJsonRejectsWholeCatalogWhenAnyTokenIsInvalid()
    {
        var (service, store, _) = CreateService();
        var validToken = Token("TST", "0x1111111111111111111111111111111111111111");
        var invalidToken = Token("ETH", "0x2222222222222222222222222222222222222222");

        var result = await service.ImportJsonAsync(
            TransferJson(validToken, invalidToken),
            TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, error => error.Contains("reserved", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, store.Replacements);
    }

    [Fact]
    public async Task ImportJsonReturnsReadableErrorForInvalidJson()
    {
        var (service, store, _) = CreateService();

        var result = await service.ImportJsonAsync("{ invalid", TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.NotEmpty(result.Errors);
        Assert.Equal(0, store.Replacements);
    }

    [Fact]
    public async Task ImportJsonReportsNullRequiredValuesWithoutCallingTheJsonInvalid()
    {
        var (service, store, _) = CreateService();
        var token = JObject.Parse(JArray.Parse(
            TransferJson(Token("TST", "0x1111111111111111111111111111111111111111")))[0]!.ToString());
        token[nameof(FungibleTokenCatalogEntry.Divisibility)] = JValue.CreateNull();

        var result = await service.ImportJsonAsync($"[{token}]", TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, error => error.Contains("null values", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Errors, error => error.Contains("not valid", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, store.Replacements);
    }

    private static (
        FungibleTokenCatalogTransferService Service,
        FakeFungibleTokenStore Store,
        FungibleTokenCatalog Catalog) CreateService(ChainRegistry? registry = null)
    {
        var store = new FakeFungibleTokenStore();
        registry ??= ChainRegistry.From(new ConfigurationBuilder().Build());
        var catalog = new FungibleTokenCatalog(store, registry, NullLogger<FungibleTokenCatalog>.Instance);
        var handlers = new PaymentMethodHandlerDictionary([]);
        var currencies = new CurrencyNameTable([], NullLogger<CurrencyNameTable>.Instance);
        return (
            new FungibleTokenCatalogTransferService(
                catalog,
                registry,
                handlers,
                currencies,
                new FixedTokenMetadataReader(18)),
            store,
            catalog);
    }

    private sealed class FixedTokenMetadataReader(int divisibility) : IFungibleTokenMetadataReader
    {
        public Task<FungibleTokenMetadataResult> ReadDivisibility(
            string chainKey,
            string contractAddress,
            CancellationToken cancellationToken) =>
            Task.FromResult(new FungibleTokenMetadataResult(divisibility, null));
    }

    private static FungibleTokenCatalogEntry Token(string code, string address) => new()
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

    private static string TransferJson(params FungibleTokenCatalogEntry[] tokens) =>
        JsonConvert.SerializeObject(tokens.Select(token => new FungibleTokenTransferEntry
        {
            Name = token.Name,
            Code = token.Code,
            Symbol = token.Symbol,
            SvgIcon = token.SvgIcon,
            Divisibility = token.Divisibility,
            DefaultRateRule = token.DefaultRateRule,
            Addresses = token.Addresses.Select(address => new FungibleTokenTransferAddress
            {
                ChainKey = address.ChainKey,
                SmartContractAddress = address.SmartContractAddress,
                Divisibility = address.Divisibility
            }).ToList()
        }));
}
