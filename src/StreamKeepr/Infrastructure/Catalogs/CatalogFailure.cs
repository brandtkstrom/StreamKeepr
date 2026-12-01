using StreamKeepr.Infrastructure.Twitch;

namespace StreamKeepr.Infrastructure.Catalogs;

/// <summary>Why a catalog source failed, so diagnostics never report a fake success status.</summary>
internal enum CatalogFailureKind
{
    HttpStatus,
    InvalidPayload,
    TooLarge,
}

/// <summary>
/// The failure a catalog source throws on a transport or payload problem. Emote providers and
/// badge sources stay separate seams (ADR-0011) and each keeps its own exception type with its
/// own message; this base is only what the shared failure projection needs to read.
/// </summary>
internal abstract class CatalogSourceException(
    int? httpStatus,
    string message,
    CatalogFailureKind kind) : Exception(message)
{
    /// <summary>The HTTP status, or null when the failure is not an HTTP response.</summary>
    public int? HttpStatus { get; } = httpStatus;

    public CatalogFailureKind Kind { get; } = kind;
}

/// <summary>
/// Classifies a catalog or channel-resolution failure into the structured <c>HttpStatus</c> and
/// <c>Reason</c> log properties. <c>HttpStatus</c> is null unless a real HTTP response status is
/// known, never a placeholder.
/// </summary>
internal static class CatalogFailure
{
    public static (int? HttpStatus, string Reason) Describe(Exception exception) =>
        exception switch
        {
            CatalogSourceException { Kind: CatalogFailureKind.InvalidPayload } =>
                (null, "invalid-payload"),
            CatalogSourceException { Kind: CatalogFailureKind.TooLarge } =>
                (null, "too-large"),
            CatalogSourceException sourceError => (sourceError.HttpStatus, "http"),
            OperationCanceledException => (null, "timeout"),
            HttpRequestException requestError => ((int?)requestError.StatusCode, "transport"),
            // TwitchApiException carries its HTTP status only in message text, never as data.
            TwitchApiException => (null, "twitch-api"),
            _ => (null, "error"),
        };
}
