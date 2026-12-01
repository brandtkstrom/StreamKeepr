using StreamKeepr.Infrastructure.Catalogs;

namespace StreamKeepr.Infrastructure.Emotes;

/// <summary>
/// One third-party emote catalog source. Providers fetch, normalize, and assemble their own
/// image URLs; the aggregation service owns caching, ordering, dedupe, and stale fallback.
/// </summary>
internal interface IEmoteProvider
{
    /// <summary>Stable provider identifier used in responses and logs (for example, `bttv`).</summary>
    string Id { get; }

    /// <summary>
    /// Fetches and normalizes the provider's global catalog. Implementations throw
    /// <see cref="EmoteProviderException"/> on transport or payload failures.
    /// </summary>
    Task<IReadOnlyList<EmoteCatalogEntry>> GetGlobalAsync(CancellationToken ct);

    /// <summary>
    /// Fetches and normalizes one channel's catalog. `channelId` is a validated numeric Twitch
    /// user ID. A provider with no profile for the channel returns an empty catalog.
    /// </summary>
    Task<IReadOnlyList<EmoteCatalogEntry>> GetChannelAsync(string channelId, CancellationToken ct);

    /// <summary>Builds the image URLs for a validated entry.</summary>
    EmoteImageSet GetImageSet(EmoteCatalogEntry entry);
}

/// <summary>
/// One normalized emote. <c>ImageScales</c> and <c>AnimatedImageScales</c> are optional
/// provider-specific image-size metadata: each list holds the URL segments FFZ advertised (for
/// example, <c>1</c>, <c>2</c>, <c>4</c>), while BetterTTV and 7TV leave them null and build
/// their own fixed sets. The <c>srcset</c> descriptor appends <c>x</c> to each segment.
/// </summary>
internal sealed record EmoteCatalogEntry(
    string Id,
    string Code,
    bool Animated,
    IReadOnlyList<string>? ImageScales = null,
    IReadOnlyList<string>? AnimatedImageScales = null);

internal sealed record EmoteImageSet(string Src, string SrcSet)
{
    /// <summary>Builds the 1x/2x/3x set from a size-to-URL function.</summary>
    public static EmoteImageSet ForSizes(Func<string, string> url) =>
        new(url("1x"), $"{url("1x")} 1x, {url("2x")} 2x, {url("3x")} 3x");
}

internal static class BttvEmoteImage
{
    /// <summary>
    /// Builds BetterTTV's image URLs. The path shape is BetterTTV-specific: other providers name
    /// their assets differently, so each provider builds its own.
    /// </summary>
    /// <param name="host">Absolute CDN origin without a trailing slash.</param>
    /// <remarks>Animation is always on: an animated emote serves its animated asset.</remarks>
    public static EmoteImageSet Create(string host, EmoteCatalogEntry entry) =>
        EmoteImageSet.ForSizes(size => $"{host}/emote/{entry.Id}/{size}.webp");
}

/// <summary>A provider failure that carries enough context for the service's single warning.</summary>
internal sealed class EmoteProviderException(
    string providerId,
    int? httpStatus,
    string message,
    CatalogFailureKind kind = CatalogFailureKind.HttpStatus)
    : CatalogSourceException(httpStatus, message, kind)
{
    public string ProviderId { get; } = providerId;

    /// <summary>A non-success response from the provider, classified as an HTTP failure.</summary>
    public static EmoteProviderException HttpFailure(
        string providerId, string providerName, HttpResponseMessage response, string scope) =>
        new(
            providerId,
            (int)response.StatusCode,
            $"{providerName} {scope} catalog request failed with HTTP {(int)response.StatusCode}.");

    /// <summary>A body that is not the catalog the provider documents for this scope.</summary>
    public static EmoteProviderException InvalidPayload(
        string providerId, string providerName, string scope) =>
        new(
            providerId,
            httpStatus: null,
            $"{providerName} returned an invalid {scope} catalog.",
            CatalogFailureKind.InvalidPayload);

    /// <summary>A body larger than <see cref="EmoteCatalogRules.MaxResponseBytes"/>.</summary>
    public static EmoteProviderException ResponseTooLarge(string providerId, string providerName) =>
        new(
            providerId,
            httpStatus: null,
            $"{providerName} catalog response exceeded the response size limit.",
            CatalogFailureKind.TooLarge);
}
