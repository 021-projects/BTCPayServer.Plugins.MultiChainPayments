using BTCPayServer.Plugins.MultiChainPayments.Services;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class RpcHeaderParserTests
{
    [Fact]
    public void ParsesHeadersAndPreservesColonsInValues()
    {
        var valid = RpcHeaderParser.TryParse(
            "Authorization: Bearer token:part\nX-API-Key: key",
            out var parsed,
            out var error);

        Assert.True(valid, error);
        Assert.Equal("Authorization: Bearer token:part\nX-API-Key: key", parsed.Text);
        Assert.Equal("Bearer token:part", parsed.Headers[0].Value);
        Assert.Equal(2, parsed.Headers.Count);
    }

    [Theory]
    [InlineData("Missing separator")]
    [InlineData("Bad Header: value")]
    [InlineData("X-Header: first\rvalue")]
    [InlineData("Content-Type: application/json")]
    public void RejectsMalformedHeaders(string headers)
    {
        var valid = RpcHeaderParser.TryParse(headers, out _, out var error);

        Assert.False(valid);
        Assert.NotNull(error);
    }

    [Fact]
    public void EmptyInputProducesNoHeaders()
    {
        var valid = RpcHeaderParser.TryParse(null, out var parsed, out var error);

        Assert.True(valid, error);
        Assert.Empty(parsed.Headers);
        Assert.Equal("", parsed.Text);
    }
}
