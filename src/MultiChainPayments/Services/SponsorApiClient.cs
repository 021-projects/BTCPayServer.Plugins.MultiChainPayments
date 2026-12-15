// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0
// 
// MCPL-AD-COMPONENT

using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public sealed class SponsorApiClient : ISponsorApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly Uri _apiBaseUri;

    /// <param name="apiBaseUri">The Sponsor API root, including its API prefix (for example, <c>http://localhost:8000/api</c>).</param>
    public SponsorApiClient(HttpClient httpClient, Uri apiBaseUri)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(apiBaseUri);
        if (!apiBaseUri.IsAbsoluteUri || apiBaseUri.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(apiBaseUri.Query) || !string.IsNullOrEmpty(apiBaseUri.Fragment))
            throw new ArgumentException("The Sponsor API base URI must be an absolute HTTP(S) URI without a query or fragment.", nameof(apiBaseUri));

        _httpClient = httpClient;
        var baseUriBuilder = new UriBuilder(apiBaseUri);
        if (!baseUriBuilder.Path.EndsWith("/", StringComparison.Ordinal))
            baseUriBuilder.Path += "/";
        _apiBaseUri = baseUriBuilder.Uri;
    }

    public Task<NetworkSponsorMetadata> GetNetworkSponsorMetadataAsync(
        string chainKey,
        CancellationToken cancellationToken = default) =>
        GetForChainAsync<NetworkSponsorMetadata>(chainKey, "sponsors/meta", cancellationToken);

    public Task<NetworkSponsorsResponse> GetNetworkSponsorsAsync(
        string chainKey,
        CancellationToken cancellationToken = default) =>
        GetForChainAsync<NetworkSponsorsResponse>(chainKey, "sponsors", cancellationToken);

    public Task<TokenSponsorMetadata> GetTokenSponsorMetadataAsync(
        string chainKey,
        CancellationToken cancellationToken = default) =>
        GetForChainAsync<TokenSponsorMetadata>(chainKey, "tokens/sponsors/meta", cancellationToken);

    public Task<TokenSponsorsResponse> GetTokenSponsorsAsync(
        string chainKey,
        CancellationToken cancellationToken = default) =>
        GetForChainAsync<TokenSponsorsResponse>(chainKey, "tokens/sponsors", cancellationToken);

    public Task<TokenSponsorMetadata> GetGlobalTokenSponsorMetadataAsync(
        CancellationToken cancellationToken = default) =>
        GetAsync<TokenSponsorMetadata>("v1/tokens/sponsors/meta", cancellationToken);

    public Task<TokenSponsorsResponse> GetGlobalTokenSponsorsAsync(
        CancellationToken cancellationToken = default) =>
        GetAsync<TokenSponsorsResponse>("v1/tokens/sponsors", cancellationToken);

    public Task<SponsoredCheckoutLinksMetadata> GetSponsoredCheckoutLinksMetadataAsync(
        CancellationToken cancellationToken = default) =>
        GetAsync<SponsoredCheckoutLinksMetadata>("v1/sponsored-checkout-links/meta", cancellationToken);

    public Task<SponsoredCheckoutLinksResponse> GetSponsoredCheckoutLinksAsync(
        CancellationToken cancellationToken = default) =>
        GetAsync<SponsoredCheckoutLinksResponse>("v1/sponsored-checkout-links", cancellationToken);

    private Task<TResponse> GetForChainAsync<TResponse>(
        string chainKey,
        string resourcePath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chainKey);
        return GetAsync<TResponse>($"v1/{Uri.EscapeDataString(chainKey)}/{resourcePath}", cancellationToken);
    }

    private async Task<TResponse> GetAsync<TResponse>(
        string relativePath,
        CancellationToken cancellationToken)
    {
        var requestUri = new Uri(_apiBaseUri, relativePath);
        using var response = await _httpClient.GetAsync(
            requestUri,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        var result = await response.Content.ReadFromJsonAsync<TResponse>(JsonOptions, cancellationToken);
        return result ?? throw new JsonException($"The Sponsor API returned an empty response for '{requestUri}'.");
    }
}
