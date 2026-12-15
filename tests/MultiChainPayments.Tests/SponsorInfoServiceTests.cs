using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace MultiChainPayments.Tests;

public sealed class SponsorInfoServiceTests
{
    [Fact]
    public async Task NetworkSponsorsRefreshOnlyWhenVisibleMetadataIsNewer()
    {
        var api = new FakeSponsorApiClient
        {
            NetworkMetadata = new NetworkSponsorMetadata(
                true, DateTimeOffset.Parse("2026-01-01T00:00:00Z"), "Sponsors", "Description", default, "Disclaimer"),
            NetworkResponse = new NetworkSponsorsResponse([])
        };
        var service = CreateService(api);

        var result = await service.GetNetworkSponsorsAsync("ethereum");
        await service.GetNetworkSponsorsAsync("ethereum");

        Assert.Equal("Sponsors", result?.Title);
        api.NetworkMetadata = api.NetworkMetadata with { Title = "Updated sponsors" };
        result = await service.GetNetworkSponsorsAsync("ethereum");

        Assert.Equal("Updated sponsors", result?.Title);
        Assert.Equal(3, api.NetworkMetadataCalls);
        Assert.Equal(1, api.NetworkSponsorsCalls);
    }

    [Fact]
    public async Task HiddenNetworkSponsorsClearTheCachedResponse()
    {
        var api = new FakeSponsorApiClient
        {
            NetworkMetadata = new NetworkSponsorMetadata(
                true, DateTimeOffset.Parse("2026-01-01T00:00:00Z"), "Sponsors", "Description", default, "Disclaimer"),
            NetworkResponse = new NetworkSponsorsResponse([])
        };
        var service = CreateService(api);

        Assert.NotNull(await service.GetNetworkSponsorsAsync("ethereum"));
        api.NetworkMetadata = new NetworkSponsorMetadata(false, null, "", "", default, "");

        Assert.Null(await service.GetNetworkSponsorsAsync("ethereum"));
        Assert.Equal(1, api.NetworkSponsorsCalls);
    }

    [Fact]
    public async Task NetworkSponsorRefreshFailureReturnsCachedData()
    {
        var api = new FakeSponsorApiClient
        {
            NetworkMetadata = new NetworkSponsorMetadata(
                true, DateTimeOffset.Parse("2026-01-01T00:00:00Z"), "Sponsors", "Description", default, "Disclaimer"),
            NetworkResponse = new NetworkSponsorsResponse([])
        };
        var service = CreateService(api);

        var cached = await service.GetNetworkSponsorsAsync("ethereum");
        api.NetworkMetadataException = new HttpRequestException("API unavailable");

        var result = await service.GetNetworkSponsorsAsync("ethereum");

        Assert.Equal(cached, result);
        Assert.Equal(1, api.NetworkSponsorsCalls);
    }

    [Fact]
    public async Task ChainTokenSponsorsRefreshOnlyWhenMetadataHasSponsorsAndIsNewer()
    {
        var api = new FakeSponsorApiClient
        {
            TokenMetadata = new TokenSponsorMetadata(0, null, "Recommended", "Description", "Disclaimer"),
            GlobalTokenResponse = new TokenSponsorsResponse([])
        };
        var service = CreateService(api);

        Assert.Empty((await service.GetTokenSponsorsAsync("ethereum")).Items);
        api.TokenMetadata = new TokenSponsorMetadata(
            1, DateTimeOffset.Parse("2026-01-02T00:00:00Z"), "Recommended", "Description", "Disclaimer");
        await service.GetTokenSponsorsAsync("ethereum");
        await service.GetTokenSponsorsAsync("ethereum");
        api.TokenMetadata = api.TokenMetadata with { Title = "Updated recommendation" };
        var result = await service.GetTokenSponsorsAsync("ethereum");

        Assert.Equal("Updated recommendation", result.Title);
        Assert.Equal(4, api.TokenMetadataCalls);
        Assert.Equal(1, api.TokenSponsorsCalls);
    }

    [Fact]
    public async Task GlobalTokenListRefreshesOnlyWhenItsMetadataIsNewer()
    {
        var api = new FakeSponsorApiClient
        {
            GlobalTokenMetadata = new TokenSponsorMetadata(
                1, DateTimeOffset.Parse("2026-01-02T00:00:00Z"), "Featured", "Description", "Disclaimer"),
            GlobalTokenResponse = new TokenSponsorsResponse([])
        };
        var service = CreateService(api);

        await service.GetGlobalTokenSponsorsAsync();
        await service.GetGlobalTokenSponsorsAsync();

        Assert.Equal(2, api.GlobalTokenMetadataCalls);
        Assert.Equal(1, api.MetadataCallsAtGlobalFetch);
        Assert.Equal(1, api.GlobalTokenSponsorsCalls);
    }

    [Fact]
    public async Task SponsoredCheckoutLinksAreCachedAndBrokenRefreshesKeepCachedData()
    {
        var api = new FakeSponsorApiClient
        {
            SponsoredCheckoutLinksMetadata = new SponsoredCheckoutLinksMetadata(1, null),
            SponsoredCheckoutLinksResponse = new SponsoredCheckoutLinksResponse(
            [
                new SponsoredCheckoutLink(null, null, "Pay with crypto", "https://example.com/checkout", "primary"),
                new SponsoredCheckoutLink(null, null, "Unsafe link", "javascript:alert(1)", "primary")
            ])
        };
        var service = CreateService(api);

        var cached = await service.GetSponsoredCheckoutLinksAsync();
        await service.GetSponsoredCheckoutLinksAsync();

        Assert.Single(cached);
        Assert.Equal("Pay with crypto", cached[0].Title);
        Assert.Equal(1, api.SponsoredCheckoutLinksCalls);

        api.SponsoredCheckoutLinksMetadata = new SponsoredCheckoutLinksMetadata(
            1, DateTimeOffset.Parse("2026-01-03T00:00:00Z"));
        api.SponsoredCheckoutLinksResponse = new SponsoredCheckoutLinksResponse(null);

        var result = await service.GetSponsoredCheckoutLinksAsync();

        Assert.Equal(cached, result);
        Assert.Equal(2, api.SponsoredCheckoutLinksCalls);
    }

    private static SponsorInfoService CreateService(FakeSponsorApiClient api) =>
        new(api, NullLogger<SponsorInfoService>.Instance);

    private sealed class FakeSponsorApiClient : ISponsorApiClient
    {
        public NetworkSponsorMetadata NetworkMetadata { get; set; } =
            new(false, null, "", "", default, "");
        public Exception? NetworkMetadataException { get; set; }
        public NetworkSponsorsResponse NetworkResponse { get; set; } = new([]);
        public TokenSponsorMetadata TokenMetadata { get; set; } =
            new(0, null, "Recommended", "Description", "Disclaimer");
        public TokenSponsorMetadata GlobalTokenMetadata { get; set; } =
            new(0, null, "Featured", "Description", "Disclaimer");
        public TokenSponsorsResponse GlobalTokenResponse { get; set; } = new([]);
        public SponsoredCheckoutLinksMetadata SponsoredCheckoutLinksMetadata { get; set; } = new(0, null);
        public SponsoredCheckoutLinksResponse SponsoredCheckoutLinksResponse { get; set; } = new([]);
        public int NetworkMetadataCalls { get; private set; }
        public int NetworkSponsorsCalls { get; private set; }
        public int TokenMetadataCalls { get; private set; }
        public int TokenSponsorsCalls { get; private set; }
        public int GlobalTokenMetadataCalls { get; private set; }
        public int GlobalTokenSponsorsCalls { get; private set; }
        public int MetadataCallsAtGlobalFetch { get; private set; }
        public int SponsoredCheckoutLinksMetadataCalls { get; private set; }
        public int SponsoredCheckoutLinksCalls { get; private set; }

        public Task<NetworkSponsorMetadata> GetNetworkSponsorMetadataAsync(
            string chainKey,
            CancellationToken cancellationToken = default)
        {
            NetworkMetadataCalls++;
            if (NetworkMetadataException is not null)
                throw NetworkMetadataException;
            return Task.FromResult(NetworkMetadata);
        }

        public Task<NetworkSponsorsResponse> GetNetworkSponsorsAsync(
            string chainKey,
            CancellationToken cancellationToken = default)
        {
            NetworkSponsorsCalls++;
            return Task.FromResult(NetworkResponse);
        }

        public Task<TokenSponsorMetadata> GetTokenSponsorMetadataAsync(
            string chainKey,
            CancellationToken cancellationToken = default)
        {
            TokenMetadataCalls++;
            return Task.FromResult(TokenMetadata);
        }

        public Task<TokenSponsorsResponse> GetTokenSponsorsAsync(
            string chainKey,
            CancellationToken cancellationToken = default)
        {
            TokenSponsorsCalls++;
            return Task.FromResult(GlobalTokenResponse);
        }

        public Task<TokenSponsorMetadata> GetGlobalTokenSponsorMetadataAsync(CancellationToken cancellationToken = default)
        {
            GlobalTokenMetadataCalls++;
            return Task.FromResult(GlobalTokenMetadata);
        }

        public Task<TokenSponsorsResponse> GetGlobalTokenSponsorsAsync(CancellationToken cancellationToken = default)
        {
            GlobalTokenSponsorsCalls++;
            MetadataCallsAtGlobalFetch = GlobalTokenMetadataCalls;
            return Task.FromResult(GlobalTokenResponse);
        }

        public Task<SponsoredCheckoutLinksMetadata> GetSponsoredCheckoutLinksMetadataAsync(
            CancellationToken cancellationToken = default)
        {
            SponsoredCheckoutLinksMetadataCalls++;
            return Task.FromResult(SponsoredCheckoutLinksMetadata);
        }

        public Task<SponsoredCheckoutLinksResponse> GetSponsoredCheckoutLinksAsync(
            CancellationToken cancellationToken = default)
        {
            SponsoredCheckoutLinksCalls++;
            return Task.FromResult(SponsoredCheckoutLinksResponse);
        }
    }
}
