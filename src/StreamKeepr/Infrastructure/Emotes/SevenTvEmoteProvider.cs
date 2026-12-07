using System.Text.Json.Serialization;
using StreamKeepr.Infrastructure.Twitch;

namespace StreamKeepr.Infrastructure.Emotes;

/// <summary>
/// 7TV global and channel emotes through the shared provider seam. The set-entry <c>name</c> is
/// the code viewers type; the nested emote <c>name</c> is the emote's original name and differs
/// for renamed emotes, so only the set entry is read. An animated emote's still frame is the
/// <c>_static</c> file, which is no longer served: animation is always on (ADR-0011 addendum).
/// </summary>
internal sealed class SevenTvEmoteProvider(IHttpClientFactory httpFactory) : IEmoteProvider
{
    public const string ProviderId = "7tv";
    public const string DisplayName = "7TV";
    public const string GlobalPath = "v3/emote-sets/global";
    public const string UserPath = "v3/users/twitch";
    public const string EmoteSetPath = "v3/emote-sets";

    private const string ImageHost = "https://cdn.7tv.app";

    /// <summary>Set-entry flag bit 0 marks a zero-width emote, which v1 does not stack.</summary>
    private const int ZeroWidthFlag = 1;

    public string Id => ProviderId;

    public async Task<IReadOnlyList<EmoteCatalogEntry>> GetGlobalAsync(CancellationToken ct)
    {
        using HttpClient http = httpFactory.CreateClient(EmoteHttpClients.SevenTv);

        // The global set is never absent, so a 404 there stays a failure.
        SevenTvEmoteSet set = await EmoteJsonReader.GetRequiredAsync<SevenTvEmoteSet>(
            http, GlobalPath, ProviderId, DisplayName, "global", ct);
        return Normalize(set.Emotes);
    }

    public async Task<IReadOnlyList<EmoteCatalogEntry>> GetChannelAsync(
        string channelId, CancellationToken ct)
    {
        if (!TwitchUserId.IsValid(channelId))
            throw new ArgumentException("A numeric Twitch user ID is required.", nameof(channelId));

        // One client serves the profile lookup and the optional follow-up set request.
        using HttpClient http = httpFactory.CreateClient(EmoteHttpClients.SevenTv);

        // A numeric ID with no 7TV profile is an available channel without emotes.
        SevenTvUser? user = await EmoteJsonReader.GetOptionalAsync<SevenTvUser>(
            http, $"{UserPath}/{channelId}", ProviderId, DisplayName, "channel", ct);
        if (user is null)
            return [];

        if (user.EmoteSet is not null)
            return Normalize(user.EmoteSet.Emotes);

        // The documented shape can carry only the set ID; the ID comes from an untrusted payload,
        // so it is validated before it becomes a path segment.
        if (user.EmoteSetId is not { } setId)
            return [];

        if (!EmoteCatalogRules.IsValidSevenTvId(setId))
            throw EmoteProviderException.InvalidPayload(ProviderId, DisplayName, "channel");

        // A channel whose set was removed is an available channel without emotes.
        SevenTvEmoteSet? set = await EmoteJsonReader.GetOptionalAsync<SevenTvEmoteSet>(
            http, $"{EmoteSetPath}/{setId}", ProviderId, DisplayName, "channel", ct);
        return set is null ? [] : Normalize(set.Emotes);
    }

    private static EmoteCatalogEntry[] Normalize(IEnumerable<SevenTvSetEmote?>? emotes)
    {
        if (emotes is null)
            return [];

        var entries = new List<EmoteCatalogEntry>();
        foreach (SevenTvSetEmote? emote in emotes)
        {
            if (emote is null ||
                !EmoteCatalogRules.IsValidSevenTvId(emote.Id) ||
                !EmoteCatalogRules.IsValidCode(emote.Name) ||
                (emote.Flags & ZeroWidthFlag) != 0)
            {
                continue;
            }

            entries.Add(new EmoteCatalogEntry(emote.Id!, emote.Name!, emote.Data?.Animated ?? false));
        }

        return [.. entries];
    }

    public EmoteImageSet GetImageSet(EmoteCatalogEntry entry)
    {
        // Animation is always on: the unsuffixed asset is the animation for an animated emote and
        // the only image for a static one (7TV publishes a _static file for animated emotes only).
        return EmoteImageSet.ForSizes(size => $"{ImageHost}/emote/{entry.Id}/{size}.webp");
    }
}

/// <summary>The 7TV user payload; the catalog arrives inline or by set ID.</summary>
internal sealed record SevenTvUser(
    [property: JsonPropertyName("emote_set_id")] string? EmoteSetId = null,
    [property: JsonPropertyName("emote_set")] SevenTvEmoteSet? EmoteSet = null);

internal sealed record SevenTvEmoteSet(
    [property: JsonPropertyName("emotes")] SevenTvSetEmote[]? Emotes = null);

/// <summary>
/// One emote as the set lists it. <c>Name</c> is the channel's chosen code; <c>Flags</c> is the
/// set-entry flag word (bit 0 is zero-width), not the emote's own flag word.
/// </summary>
internal sealed record SevenTvSetEmote(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("flags")] int Flags = 0,
    [property: JsonPropertyName("data")] SevenTvEmoteData? Data = null);

internal sealed record SevenTvEmoteData(
    [property: JsonPropertyName("animated")] bool Animated = false);
