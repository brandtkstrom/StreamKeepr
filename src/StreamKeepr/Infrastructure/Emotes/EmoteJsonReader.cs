using System.Net;
using System.Text.Json;
using StreamKeepr.Infrastructure.Http;

namespace StreamKeepr.Infrastructure.Emotes;

/// <summary>
/// The bounded JSON GET that every third-party emote catalog request shares: headers-first
/// <c>GET</c>, non-success status mapping, the <see cref="EmoteCatalogRules.MaxResponseBytes"/>
/// body cap, web-default deserialization, and null-body rejection, all reported as
/// <see cref="EmoteProviderException"/>. Transport failures and cancellation propagate unchanged.
/// The caller owns the <see cref="HttpClient"/> so one client can serve a lookup and its
/// follow-up request. Emote-only: badge sources keep their own Helix-specific pipeline.
/// </summary>
internal static class EmoteJsonReader
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Reads a catalog that must exist: HTTP 404 is a failure like any other non-success status.
    /// </summary>
    /// <returns>The deserialized payload, never <see langword="null"/>.</returns>
    public static async Task<T> GetRequiredAsync<T>(
        HttpClient http,
        string path,
        string providerId,
        string providerName,
        string scope,
        CancellationToken ct)
        where T : class =>
        await GetAsync<T>(http, path, providerId, providerName, scope, notFoundIsEmpty: false, ct)
        ?? throw new InvalidOperationException("A required emote catalog read returned no payload.");

    /// <summary>
    /// Reads a catalog that may legitimately be absent.
    /// </summary>
    /// <returns>
    /// <see langword="null"/> only for HTTP 404; a literal JSON <c>null</c> body is an invalid
    /// payload, not an absent catalog.
    /// </returns>
    public static Task<T?> GetOptionalAsync<T>(
        HttpClient http,
        string path,
        string providerId,
        string providerName,
        string scope,
        CancellationToken ct)
        where T : class =>
        GetAsync<T>(http, path, providerId, providerName, scope, notFoundIsEmpty: true, ct);

    private static async Task<T?> GetAsync<T>(
        HttpClient http,
        string path,
        string providerId,
        string providerName,
        string scope,
        bool notFoundIsEmpty,
        CancellationToken ct)
        where T : class
    {
        using HttpResponseMessage response = await http.GetAsync(
            path, HttpCompletionOption.ResponseHeadersRead, ct);

        if (notFoundIsEmpty && response.StatusCode == HttpStatusCode.NotFound)
            return null;

        if (!response.IsSuccessStatusCode)
            throw EmoteProviderException.HttpFailure(providerId, providerName, response, scope);

        byte[] body = await ResponseBodyReader.ReadAsync(
            response,
            EmoteCatalogRules.MaxResponseBytes,
            () => EmoteProviderException.ResponseTooLarge(providerId, providerName),
            ct);

        T? payload;
        try
        {
            payload = JsonSerializer.Deserialize<T>(body, Options);
        }
        catch (JsonException)
        {
            throw EmoteProviderException.InvalidPayload(providerId, providerName, scope);
        }

        return payload ?? throw EmoteProviderException.InvalidPayload(providerId, providerName, scope);
    }
}
