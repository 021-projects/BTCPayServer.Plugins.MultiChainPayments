// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0
// 
// MCPL-AD-COMPONENT

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.MultiChainPayments.Services;

public interface ISponsorApiClient
{
    Task<NetworkSponsorMetadata> GetNetworkSponsorMetadataAsync(string chainKey, CancellationToken cancellationToken = default);
    Task<NetworkSponsorsResponse> GetNetworkSponsorsAsync(string chainKey, CancellationToken cancellationToken = default);
    Task<TokenSponsorMetadata> GetTokenSponsorMetadataAsync(string chainKey, CancellationToken cancellationToken = default);
    Task<TokenSponsorsResponse> GetTokenSponsorsAsync(string chainKey, CancellationToken cancellationToken = default);
    Task<TokenSponsorMetadata> GetGlobalTokenSponsorMetadataAsync(CancellationToken cancellationToken = default);
    Task<TokenSponsorsResponse> GetGlobalTokenSponsorsAsync(CancellationToken cancellationToken = default);
    Task<SponsoredCheckoutLinksMetadata> GetSponsoredCheckoutLinksMetadataAsync(CancellationToken cancellationToken = default);
    Task<SponsoredCheckoutLinksResponse> GetSponsoredCheckoutLinksAsync(CancellationToken cancellationToken = default);
}

public sealed record NetworkSponsorMetadata(
    bool Visible,
    DateTimeOffset? LastUpdate,
    string Title,
    string Description,
    JsonElement Advertisement,
    string Disclaimer);

public sealed record TokenSponsorMetadata(
    int Count,
    DateTimeOffset? LastUpdate,
    string Title,
    string Description,
    string Disclaimer);

public sealed record NetworkSponsorsResponse(IReadOnlyList<NetworkSponsor> Items);

public sealed record NetworkSponsorsPartialViewModel(
    string Title,
    string Description,
    IReadOnlyList<NetworkSponsor> Items,
    JsonElement Advertisement,
    string Disclaimer);

public sealed record NetworkSponsor(
    string Name,
    string Url,
    string Logo,
    string PlacementType,
    string? Label,
    string? Category,
    string? Description);

public sealed record TokenSponsorsResponse(IReadOnlyList<SponsoredToken> Items);

public sealed record SponsoredCheckoutLinksMetadata(int? Count, DateTimeOffset? LastUpdate);

public sealed record SponsoredCheckoutLinksResponse(IReadOnlyList<SponsoredCheckoutLink>? Items);

public sealed record SponsoredCheckoutLink(
    string? ChainKey,
    string? TokenCode,
    string? Title,
    string? Url,
    string? Style);

public sealed record SponsoredToken(
    string Name,
    string Symbol,
    string? Chain,
    string Url,
    string Logo,
    string? Description,
    string? AffiliateActionText);
