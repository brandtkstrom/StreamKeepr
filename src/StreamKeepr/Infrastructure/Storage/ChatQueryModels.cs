using System.Text.Json.Serialization;

namespace StreamKeepr.Infrastructure.Storage;

// The chat query's public wire shape. These records are independent of the stored chat rows
// (ChatStorageModels) so neither the record store nor the API can change the other's JSON.
// Every name is pinned so a serializer-option change cannot alter the wire.

/// <summary>A badge shown on a chat message.</summary>
public sealed record ChatQueryBadge(
    [property: JsonPropertyName("set")] string Set,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("info")] string? Info);

/// <summary>An emote in a chat message, with its positions in Unicode code points.</summary>
public sealed record ChatQueryEmote(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("ranges")] IReadOnlyList<ChatQueryEmoteRange> Ranges);

/// <summary>One emote occurrence, as an inclusive range of Unicode code points.</summary>
public sealed record ChatQueryEmoteRange(
    [property: JsonPropertyName("from")] int From,
    [property: JsonPropertyName("to")] int To);

/// <summary>The parent message quoted by a reply.</summary>
public sealed record ChatQueryReply(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("login")] string? Login,
    [property: JsonPropertyName("display")] string? Display,
    [property: JsonPropertyName("text")] string? Text);

/// <summary>One chat message in a query window; <c>Mt</c> is its media time in seconds.</summary>
public sealed record ChatQueryMessage(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("mt")] double Mt,
    [property: JsonPropertyName("at")] long At,
    [property: JsonPropertyName("uid")] string? Uid,
    [property: JsonPropertyName("login")] string Login,
    [property: JsonPropertyName("display")] string Display,
    [property: JsonPropertyName("color")] string? Color,
    [property: JsonPropertyName("badges")] IReadOnlyList<ChatQueryBadge> Badges,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("emotes")] IReadOnlyList<ChatQueryEmote> Emotes,
    [property: JsonPropertyName("bits")] int? Bits,
    [property: JsonPropertyName("reply")] ChatQueryReply? Reply,
    [property: JsonPropertyName("action")] bool Action,
    [property: JsonPropertyName("highlighted")] bool Highlighted = false,
    [property: JsonPropertyName("firstMessage")] bool FirstMessage = false);

/// <summary>
/// A stretch with no chat. <c>From</c>/<c>To</c> are media seconds; <c>Seconds</c> is the
/// wall-clock length, which differs for the zero-width media point between two parts.
/// </summary>
public sealed record ChatQueryGap(
    [property: JsonPropertyName("from")] double From,
    [property: JsonPropertyName("to")] double To,
    [property: JsonPropertyName("seconds")] double Seconds);

/// <summary>The public response envelope of a chat window.</summary>
public sealed record ChatQueryResult(
    [property: JsonPropertyName("recordingId")] string RecordingId,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("hasChat")] bool HasChat,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("leadInSec")] int LeadInSec,
    [property: JsonPropertyName("fromSec")] double FromSec,
    [property: JsonPropertyName("toSec")] double ToSec,
    [property: JsonPropertyName("syncOffsetSec")] double SyncOffsetSec,
    [property: JsonPropertyName("messages")] IReadOnlyList<ChatQueryMessage> Messages,
    [property: JsonPropertyName("gaps")] IReadOnlyList<ChatQueryGap> Gaps,
    [property: JsonPropertyName("hasMoreBefore")] bool HasMoreBefore,
    [property: JsonPropertyName("hasMoreAfter")] bool HasMoreAfter,
    [property: JsonPropertyName("v")] int Version = 1);
