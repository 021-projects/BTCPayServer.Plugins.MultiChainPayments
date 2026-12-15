using BTCPayServer.Plugins.MultiChainPayments.Chains;
using BTCPayServer.Plugins.MultiChainPayments.Payments;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class FungibleTokenSvgTests
{
    private const string SvgStart = "<svg xmlns=\"http://www.w3.org/2000/svg\"";

    [Fact]
    public void AcceptsValidSvgContentWithoutSanitizingIt()
    {
        var input = $"{SvgStart} viewBox=\"0 0 10 10\" onload=\"alert(1)\">" +
            "<script>alert(1)</script><foreignObject><div>content</div></foreignObject>" +
            "<path d=\"M0 0\" fill=\"url(https://example.com/image.svg#x)\"/></svg>";

        Assert.True(FungibleTokenSvg.TryValidate(input, out var validated, out var error), error);
        Assert.Equal(input, validated);
    }

    [Fact]
    public void RejectsDtdXxeAndOversizedInput()
    {
        var xxe = "<!DOCTYPE svg [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]>" +
            "<svg xmlns=\"http://www.w3.org/2000/svg\">&xxe;</svg>";

        Assert.False(FungibleTokenSvg.TryValidate(xxe, out _, out _));
        Assert.False(FungibleTokenSvg.TryValidate(new string(' ', 8_388_609), out _, out _));
    }

    [Theory]
    [InlineData("not xml")]
    [InlineData("<root xmlns=\"http://www.w3.org/2000/svg\"/>")]
    [InlineData("<svg/>")]
    public void RejectsMalformedOrNonSvgDocuments(string input)
    {
        Assert.False(FungibleTokenSvg.TryValidate(input, out _, out _));
    }

    [Fact]
    public void TokenNormalizationCanonicalizesFieldsAndRejectsReservedNativeCode()
    {
        var token = new FungibleTokenConfiguration
        {
            ChainKey = " Ethereum ",
            SmartContractAddress = "0x1111111111111111111111111111111111111111",
            Name = "  Example Token ",
            Code = " ex1 ",
            Symbol = " EX ",
            Divisibility = 18,
            InvoiceDivisibility = 6,
            SvgIcon = $"{SvgStart}><path d=\"M0 0\"/></svg>"
        };
        var registry = ChainRegistry.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        var originalSvg = token.SvgIcon;
        Assert.True(FungibleTokenCatalog.TryNormalize(token, registry, out var error), error);
        Assert.Equal(originalSvg, token.SvgIcon);
        Assert.Equal("ethereum", token.ChainKey);
        Assert.Equal("EX1", token.Code);
        Assert.Equal("Example Token", token.Name);
        var reservedCode = new FungibleTokenConfiguration
        {
            ChainKey = "ethereum",
            SmartContractAddress = "0x2222222222222222222222222222222222222222",
            Name = "Native collision",
            Code = "ETH",
            Symbol = "ETH",
            Divisibility = 18,
            InvoiceDivisibility = 6,
            SvgIcon = $"{SvgStart}><path d=\"M0 0\"/></svg>"
        };
        Assert.False(FungibleTokenCatalog.TryNormalize(reservedCode, registry, out _));
    }

    [Fact]
    public void TokenNormalizationUsesDefaultIconWhenSvgIsMissing()
    {
        var token = new FungibleTokenConfiguration
        {
            ChainKey = "ethereum",
            SmartContractAddress = "0x1111111111111111111111111111111111111111",
            Name = "Example Token",
            Code = "EX1",
            Symbol = "EX",
            Divisibility = 18,
            InvoiceDivisibility = 6,
            SvgIcon = ""
        };
        var registry = ChainRegistry.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        Assert.True(FungibleTokenCatalog.TryNormalize(token, registry, out var error), error);
        Assert.Contains("fill=\"#f0c419\"", token.SvgIcon);
        Assert.Contains("fill=\"#7f6012\"", token.SvgIcon);
    }
}
