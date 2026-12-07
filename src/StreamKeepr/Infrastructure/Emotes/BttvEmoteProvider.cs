using System.Text.Json;
using StreamKeepr.Infrastructure.Twitch;

namespace StreamKeepr.Infrastructure.Emotes;

/// <summary>
/// BetterTTV's unauthenticated cached catalogs: the global catalog for every channel and the
/// channel catalog when a numeric Twitch user ID is known.
/// </summary>
internal sealed class BttvEmoteProvider(IHttpClientFactory httpFactory) : IEmoteProvider
{
    public const string ProviderId = "bttv";
    public const string DisplayName = "BetterTTV";
    public const string GlobalPath = "3/cached/emotes/global";
    public const string ChannelPath = "3/cached/users/twitch";

    private const string ImageHost = "https://cdn.betterttv.net";

    public string Id => ProviderId;

    public async Task<IReadOnlyList<EmoteCatalogEntry>> GetGlobalAsync(CancellationToken ct)
    {
        using HttpClient http = httpFactory.CreateClient(EmoteHttpClients.Bttv);
        return await FetchGlobalAsync(http, ct);
    }

    public async Task<IReadOnlyList<EmoteCatalogEntry>> GetChannelAsync(
        string channelId, CancellationToken ct)
    {
        if (!TwitchUserId.IsValid(channelId))
            throw new ArgumentException("A numeric Twitch user ID is required.", nameof(channelId));

        using HttpClient http = httpFactory.CreateClient(EmoteHttpClients.Bttv);
        return await FetchChannelAsync(http, channelId, ct);
    }

    private static async Task<IReadOnlyList<EmoteCatalogEntry>> FetchGlobalAsync(
        HttpClient http, CancellationToken ct)
    {
        BttvEmote[] emotes = await EmoteJsonReader.GetRequiredAsync<BttvEmote[]>(
            http, GlobalPath, ProviderId, DisplayName, "global", ct);
        return Normalize(emotes);
    }

    private static async Task<IReadOnlyList<EmoteCatalogEntry>> FetchChannelAsync(
        HttpClient http, string channelId, CancellationToken ct)
    {
        // A numeric ID with no BetterTTV profile is an available channel without emotes.
        BttvChannel? payload = await EmoteJsonReader.GetOptionalAsync<BttvChannel>(
            http, $"{ChannelPath}/{channelId}", ProviderId, DisplayName, "channel", ct);
        if (payload is null)
            return [];

        // Shared entries precede channel entries so shared codes win the first-entry-wins dedupe.
        return [.. Normalize(payload.SharedEmotes), .. Normalize(payload.ChannelEmotes)];
    }

    private static EmoteCatalogEntry[] Normalize(IEnumerable<BttvEmote?>? emotes)
    {
        if (emotes is null)
            return [];

        var entries = new List<EmoteCatalogEntry>();
        foreach (BttvEmote? emote in emotes)
        {
            if (emote is null ||
                !EmoteCatalogRules.IsValidBttvEmoteId(emote.Id) ||
                !EmoteCatalogRules.IsValidCode(emote.Code) ||
                emote.Modifier ||
                HasRestrictions(emote.Restrictions))
            {
                continue;
            }

            entries.Add(new EmoteCatalogEntry(emote.Id!, emote.Code!, emote.Animated));
        }

        return [.. entries];
    }

    /// <summary>
    /// Absent, null, and empty restrictions mean "available to every viewer"; only a non-empty
    /// array or object restricts the emote, and restricted emotes are dropped because there is
    /// no viewer identity to evaluate them.
    /// </summary>
    private static bool HasRestrictions(JsonElement? restrictions)
    {
        if (restrictions is not { } value)
            return false;

        return value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => false,
            JsonValueKind.Array => value.GetArrayLength() > 0,
            JsonValueKind.Object => value.EnumerateObject().Any(),
            _ => true,
        };
    }

    public EmoteImageSet GetImageSet(EmoteCatalogEntry entry) =>
        BttvEmoteImage.Create(ImageHost, entry);
}

internal sealed record BttvEmote(
    string? Id,
    string? Code,
    bool Animated = false,
    bool Modifier = false,
    JsonElement? Restrictions = null);

/// <summary>The BetterTTV channel payload; only the two emote lists are used.</summary>
internal sealed record BttvChannel(
    BttvEmote[]? ChannelEmotes = null,
    BttvEmote[]? SharedEmotes = null);
