using System.Net;
using System.Text;
using BTCPayServer.Plugins.MultiChainPayments.Services;

namespace MultiChainPayments.Tests;

public sealed class SponsorApiClientTests
{
    [Fact]
    public async Task SponsoredCheckoutLinkEndpointsDeserializeNullableChainAndTokenKeys()
    {
        var requestedPaths = new List<string>();
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requestedPaths.Add(path);
            var body = path.EndsWith("/meta", StringComparison.Ordinal)
                ? """{"count":1,"lastUpdate":null}"""
                : """{"items":[{"chainKey":null,"tokenCode":"USDC","title":"Pay with USDC","url":"https://example.com/checkout","style":"secondary"}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }));
        var client = new SponsorApiClient(httpClient, new Uri("https://sponsors.example/api"));

        var metadata = await client.GetSponsoredCheckoutLinksMetadataAsync();
        var response = await client.GetSponsoredCheckoutLinksAsync();
        var link = Assert.Single(response.Items!);

        Assert.Equal(1, metadata.Count);
        Assert.Null(metadata.LastUpdate);
        Assert.Null(link.ChainKey);
        Assert.Equal("USDC", link.TokenCode);
        Assert.Equal(
            new[] { "/api/v1/sponsored-checkout-links/meta", "/api/v1/sponsored-checkout-links" },
            requestedPaths);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(responseFactory(request));
    }
}
