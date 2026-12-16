// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0
// 
// MCPL-AD-COMPONENT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public interface ISponsorInfoService
{
    Task<NetworkSponsorsPartialViewModel?> GetNetworkSponsorsAsync(string chainKey, CancellationToken cancellationToken = default);
    Task<SponsoredTokensPartialViewModel> GetTokenSponsorsAsync(string chainKey, CancellationToken cancellationToken = default);
    Task<SponsoredTokensPartialViewModel> GetGlobalTokenSponsorsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SponsoredCheckoutLink>> GetSponsoredCheckoutLinksAsync(CancellationToken cancellationToken = default);
}

public sealed class SponsorInfoService(
    ISponsorApiClient sponsorApiClient,
    ILogger<SponsorInfoService> logger) : ISponsorInfoService
{
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(5);
    private readonly ConcurrentDictionary<string, CacheEntry<NetworkSponsorsPartialViewModel>> _networkSponsors = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CacheEntry<SponsoredTokensPartialViewModel>> _tokenSponsors = new(StringComparer.OrdinalIgnoreCase);
    private readonly CacheEntry<SponsoredTokensPartialViewModel> _globalTokenSponsors = new();
    private readonly CacheEntry<IReadOnlyList<SponsoredCheckoutLink>> _sponsoredCheckoutLinks = new();

    public async Task<IReadOnlyList<SponsoredCheckoutLink>> GetSponsoredCheckoutLinksAsync(
        CancellationToken cancellationToken = default)
    {
        var cache = _sponsoredCheckoutLinks;
        using var timeout = CreateTimeout(cancellationToken);
        var entered = false;
        try
        {
            await cache.Gate.WaitAsync(timeout.Token);
            entered = true;

            var metadata = await sponsorApiClient.GetSponsoredCheckoutLinksMetadataAsync(timeout.Token);
            if (metadata.Count is null or < 0)
                throw new JsonException("The Sponsor API returned invalid sponsored checkout link metadata.");

            if (metadata.Count == 0)
            {
                cache.LatestCacheTime = metadata.LastUpdate;
                cache.Initialized = true;
                Volatile.Write(ref cache.Value, Array.Empty<SponsoredCheckoutLink>());
            }
            else if (!cache.Initialized || HasNewerUpdate(metadata.LastUpdate, cache.LatestCacheTime))
            {
                var response = await sponsorApiClient.GetSponsoredCheckoutLinksAsync(timeout.Token);
                if (response?.Items is null)
                    throw new JsonException("The Sponsor API returned no sponsored checkout links.");

                var items = response.Items.Where(IsValidSponsoredCheckoutLink).ToArray();
                Volatile.Write(ref cache.Value, items);
                cache.LatestCacheTime = metadata.LastUpdate;
                cache.Initialized = true;
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Fetching sponsored checkout links exceeded the {Timeout} second limit",
                FetchTimeout.TotalSeconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            logger.LogWarning(ex, "Could not refresh sponsored checkout links; using cached data");
        }
        finally
        {
            if (entered)
                cache.Gate.Release();
        }

        return Volatile.Read(ref cache.Value) ?? Array.Empty<SponsoredCheckoutLink>();
    }

    public async Task<NetworkSponsorsPartialViewModel?> GetNetworkSponsorsAsync(
        string chainKey,
        CancellationToken cancellationToken = default)
    {
        var cache = _networkSponsors.GetOrAdd(chainKey, static _ => new CacheEntry<NetworkSponsorsPartialViewModel>());
        using var timeout = CreateTimeout(cancellationToken);
        var entered = false;
        NetworkSponsorMetadata? currentMetadata = null;
        try
        {
            await cache.Gate.WaitAsync(timeout.Token);
            entered = true;

            var metadata = await sponsorApiClient.GetNetworkSponsorMetadataAsync(chainKey, timeout.Token);
            currentMetadata = metadata;
            if (!metadata.Visible)
            {
                cache.LatestCacheTime = metadata.LastUpdate;
                Volatile.Write(ref cache.Value, new NetworkSponsorsPartialViewModel(
                    metadata.Title,
                    metadata.Description,
                    Array.Empty<NetworkSponsor>(),
                    metadata.Advertisement,
                    metadata.Disclaimer));
            }
            else if (HasNewerUpdate(metadata.LastUpdate, cache.LatestCacheTime))
            {
                var response = await sponsorApiClient.GetNetworkSponsorsAsync(chainKey, timeout.Token);
                Volatile.Write(ref cache.Value, new NetworkSponsorsPartialViewModel(
                    metadata.Title,
                    metadata.Description,
                    response.Items,
                    metadata.Advertisement,
                    metadata.Disclaimer));
                cache.LatestCacheTime = metadata.LastUpdate;
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Fetching network sponsors for {Chain} exceeded the {Timeout} second limit",
                chainKey, FetchTimeout.TotalSeconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            logger.LogWarning(ex, "Could not refresh network sponsors for {Chain}; using cached data", chainKey);
        }
        finally
        {
            if (entered)
                cache.Gate.Release();
        }

        var cachedResponse = Volatile.Read(ref cache.Value);
        if (currentMetadata is not null && cachedResponse is not null)
        {
            return cachedResponse with
            {
                Title = currentMetadata.Title,
                Description = currentMetadata.Description,
                Advertisement = currentMetadata.Advertisement,
                Disclaimer = currentMetadata.Disclaimer
            };
        }

        return cachedResponse;
    }

    public async Task<SponsoredTokensPartialViewModel> GetTokenSponsorsAsync(
        string chainKey,
        CancellationToken cancellationToken = default)
    {
        var cache = _tokenSponsors.GetOrAdd(chainKey, static _ => new CacheEntry<SponsoredTokensPartialViewModel>());
        using var timeout = CreateTimeout(cancellationToken);
        var entered = false;
        TokenSponsorMetadata? currentMetadata = null;
        try
        {
            await cache.Gate.WaitAsync(timeout.Token);
            entered = true;

            var metadata = await sponsorApiClient.GetTokenSponsorMetadataAsync(chainKey, timeout.Token);
            currentMetadata = metadata;
            if (metadata.Count <= 0)
            {
                cache.LatestCacheTime = metadata.LastUpdate;
                Volatile.Write(ref cache.Value, null);
            }
            else if (HasNewerUpdate(metadata.LastUpdate, cache.LatestCacheTime))
            {
                var response = await sponsorApiClient.GetTokenSponsorsAsync(chainKey, timeout.Token);
                Volatile.Write(ref cache.Value, new SponsoredTokensPartialViewModel(
                    metadata.Title,
                    metadata.Description,
                    response.Items,
                    metadata.Disclaimer));
                cache.LatestCacheTime = metadata.LastUpdate;
            }

            if (metadata.Count > 0 && Volatile.Read(ref cache.Value) is { } cached)
            {
                Volatile.Write(ref cache.Value, cached with
                {
                    Title = metadata.Title,
                    Description = metadata.Description,
                    Disclaimer = metadata.Disclaimer
                });
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Fetching token sponsors for {Chain} exceeded the {Timeout} second limit",
                chainKey, FetchTimeout.TotalSeconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            logger.LogWarning(ex, "Could not refresh token sponsors for {Chain}; using cached data", chainKey);
        }
        finally
        {
            if (entered)
                cache.Gate.Release();
        }

        if (currentMetadata is not null)
            return new SponsoredTokensPartialViewModel(
                currentMetadata.Title,
                currentMetadata.Description,
                Volatile.Read(ref cache.Value)?.Items ?? Array.Empty<SponsoredToken>(),
                currentMetadata.Disclaimer);

        return Volatile.Read(ref cache.Value) ??
               new SponsoredTokensPartialViewModel(
                   "Recommended Tokens",
                   "Discover another payment option for your customers.",
                   Array.Empty<SponsoredToken>(),
                   $"Sponsored recommendation for {chainKey}. You decide which tokens to enable for your store.");
    }

    public async Task<SponsoredTokensPartialViewModel> GetGlobalTokenSponsorsAsync(
        CancellationToken cancellationToken = default)
    {
        var cache = _globalTokenSponsors;
        using var timeout = CreateTimeout(cancellationToken);
        var entered = false;
        TokenSponsorMetadata? currentMetadata = null;
        try
        {
            await cache.Gate.WaitAsync(timeout.Token);
            entered = true;

            var metadata = await sponsorApiClient.GetGlobalTokenSponsorMetadataAsync(timeout.Token);
            currentMetadata = metadata;
            if (metadata.Count <= 0)
            {
                cache.LatestCacheTime = metadata.LastUpdate;
                Volatile.Write(ref cache.Value, null);
            }
            else if (HasNewerUpdate(metadata.LastUpdate, cache.LatestCacheTime))
            {
                var response = await sponsorApiClient.GetGlobalTokenSponsorsAsync(timeout.Token);
                Volatile.Write(ref cache.Value, new SponsoredTokensPartialViewModel(
                    metadata.Title,
                    metadata.Description,
                    response.Items,
                    metadata.Disclaimer));
                cache.LatestCacheTime = metadata.LastUpdate;
            }

            if (metadata.Count > 0 && Volatile.Read(ref cache.Value) is { } cached)
            {
                Volatile.Write(ref cache.Value, cached with
                {
                    Title = metadata.Title,
                    Description = metadata.Description,
                    Disclaimer = metadata.Disclaimer
                });
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Fetching global token sponsors exceeded the {Timeout} second limit",
                FetchTimeout.TotalSeconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            logger.LogWarning(ex, "Could not refresh global token sponsors; using cached data");
        }
        finally
        {
            if (entered)
                cache.Gate.Release();
        }

        if (currentMetadata is not null)
            return new SponsoredTokensPartialViewModel(
                currentMetadata.Title,
                currentMetadata.Description,
                Volatile.Read(ref cache.Value)?.Items ?? Array.Empty<SponsoredToken>(),
                currentMetadata.Disclaimer);

        return Volatile.Read(ref cache.Value) ??
               new SponsoredTokensPartialViewModel(
                   "Featured Tokens",
                   "Discover tokens promoted by their ecosystems.",
                   Array.Empty<SponsoredToken>(),
                   "Sponsored placements. Not an endorsement.");
    }

    private static CancellationTokenSource CreateTimeout(CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(FetchTimeout);
        return timeout;
    }

    private static bool HasNewerUpdate(DateTimeOffset? update, DateTimeOffset? latestCacheTime) =>
        update is { } timestamp && (latestCacheTime is null || timestamp > latestCacheTime.Value);

    private static bool IsValidSponsoredCheckoutLink(SponsoredCheckoutLink? link) =>
        link is not null &&
        !string.IsNullOrWhiteSpace(link.Title) &&
        !string.IsNullOrWhiteSpace(link.Style) &&
        Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private sealed class CacheEntry<T> where T : class
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public DateTimeOffset? LatestCacheTime { get; set; }
        public bool Initialized { get; set; }
        public T? Value;
    }
}

public sealed record SponsoredTokensPartialViewModel(
    string Title,
    string Description,
    IReadOnlyList<SponsoredToken> Items,
    string Disclaimer);
