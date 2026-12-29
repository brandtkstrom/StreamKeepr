using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Infrastructure.Records;

// Rows of the record store (ADR-0014). The full schema lands in one initial migration so the
// session, chat, playback and sign-in tickets (#316-#319) can fill their tables in parallel;
// change any of these only in coordination with them. Media stays on the filesystem.

/// <summary>A watched channel. <see cref="Position"/> keeps the list in the order it was built.</summary>
public sealed class ChannelRow
{
    public required string Login { get; set; }

    public int Position { get; set; }

    public bool Paused { get; set; }

    public string? UserId { get; set; }

    public string? DisplayName { get; set; }

    public string? AvatarUrl { get; set; }

    /// <summary>An admin marked the channel Kept: every session of it is kept too (ADR-0018).</summary>
    public bool Kept { get; set; }
}

/// <summary>
/// First-start data that has been written, by name. A seed is applied once, in the same
/// transaction as its rows, so a first start that fails before seeding still seeds next time and
/// data the user later removes is never seeded again.
/// </summary>
public sealed class AppliedSeedRow
{
    public required string Name { get; set; }
}

/// <summary>
/// One emote provider's enabled flag: an app setting an admin changes (ADR-0011). A provider's
/// row is written once from <c>Chat:Emotes:*:Enabled</c> when it has none, and the stored value
/// is authoritative afterwards.
/// </summary>
public sealed class EmoteProviderSettingRow
{
    public required string ProviderId { get; set; }

    public bool Enabled { get; set; }
}

/// <summary>
/// The app-wide retention period (ADR-0017): a single row whose <see cref="Days"/> is null while
/// retention is Off. The row's existence records that the first-start value has been applied, so
/// <c>Retention:Days</c> is never read again.
/// </summary>
public sealed class RetentionSettingRow
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    public int? Days { get; set; }
}

/// <summary>One recording session; final aggregates are null until it is finalized.</summary>
public sealed class SessionRow
{
    public required string Id { get; set; }

    public required string Channel { get; set; }

    public required string StreamId { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public SessionStatus Status { get; set; }

    public DateTimeOffset? EndedAt { get; set; }

    public double? DurationSeconds { get; set; }

    public long? SizeBytes { get; set; }

    public int? PartCount { get; set; }

    public int? SegmentCount { get; set; }

    public bool HasThumbnail { get; set; }

    /// <summary>An admin marked the session Kept: it never expires (ADR-0017). Survives reopen and complete.</summary>
    public bool IsKept { get; set; }
}

/// <summary>A title or game change observed while a session recorded.</summary>
public sealed class SessionMetadataChangeRow
{
    public long Id { get; set; }

    public required string SessionId { get; set; }

    public DateTimeOffset At { get; set; }

    public required string Title { get; set; }

    public required string Game { get; set; }
}

/// <summary>Chat capture state for one session; its presence means the session has chat.</summary>
public sealed class ChatSessionRow
{
    public required string SessionId { get; set; }

    public required string Source { get; set; }

    public required string Transport { get; set; }

    public required string Status { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? EndedAt { get; set; }

    public int LeadInSeconds { get; set; }

    public DateTimeOffset? LastMessageAt { get; set; }

    public int MessageCount { get; set; }

    /// <summary>Estimated stored bytes, checked against <c>Chat:MaxBytesPerSession</c>.</summary>
    public long StoredBytes { get; set; }

    public bool Truncated { get; set; }

    public string? LastError { get; set; }

    public int? PurgedCount { get; set; }

    public DateTimeOffset? PurgedAt { get; set; }

    public bool? PurgedDeletedText { get; set; }
}

/// <summary>One captured chat message. <see cref="At"/> is Unix milliseconds, as in the chat API.</summary>
public sealed class ChatMessageRow
{
    public long Id { get; set; }

    public required string SessionId { get; set; }

    public required string MessageId { get; set; }

    public long At { get; set; }

    public bool? Local { get; set; }

    public string? UserId { get; set; }

    public required string Login { get; set; }

    public required string Display { get; set; }

    public string? Color { get; set; }

    /// <summary>JSON array of badges, in the chat API's shape.</summary>
    public required string BadgesJson { get; set; }

    /// <summary>
    /// The message text; capture always stores one. The column is nullable from the initial schema,
    /// but a finalize purge deletes a removed message's whole row instead of nulling this (ADR 0009).
    /// </summary>
    public string? Text { get; set; }

    /// <summary>JSON array of emotes, in the chat API's shape.</summary>
    public required string EmotesJson { get; set; }

    public int? Bits { get; set; }

    public string? ReplyMessageId { get; set; }

    public string? ReplyLogin { get; set; }

    public string? ReplyDisplay { get; set; }

    public string? ReplyText { get; set; }

    public bool IsAction { get; set; }

    public bool IsHighlighted { get; set; }

    public bool IsFirstMessage { get; set; }
}

/// <summary>A chat event (deletion, clear, room state, notice, gap, truncation, purge).</summary>
public sealed class ChatEventRow
{
    public long Id { get; set; }

    public required string SessionId { get; set; }

    public required string Kind { get; set; }

    public long At { get; set; }

    public string? TargetMessageId { get; set; }

    public string? TargetUserId { get; set; }

    public string? TargetLogin { get; set; }

    public long? FromAt { get; set; }

    public long? ToAt { get; set; }

    public int? Count { get; set; }

    public string? Reason { get; set; }

    public bool? EmoteOnly { get; set; }

    public bool? SubscribersOnly { get; set; }

    public bool? UniqueChat { get; set; }

    public int? SlowSeconds { get; set; }
}

/// <summary>A viewer count observed while a session recorded, as seconds after its start.</summary>
public sealed class ViewerSampleRow
{
    public long Id { get; set; }

    public required string SessionId { get; set; }

    public double OffsetSeconds { get; set; }

    public int Count { get; set; }
}

/// <summary>A Streamlink advertisement-break notice captured during a part (ADR-0019).</summary>
public sealed class AdBreakRow
{
    public long Id { get; set; }

    public required string SessionId { get; set; }

    public int Part { get; set; }

    public DateTimeOffset DetectedAt { get; set; }

    public int AnnouncedSeconds { get; set; }
}

/// <summary>An admin's custom chapter on a session's timeline (GLOSSARY: Custom chapter).</summary>
public sealed class CustomChapterRow
{
    public long Id { get; set; }

    public required string SessionId { get; set; }

    /// <summary>Whole seconds from the start of the stitched timeline.</summary>
    public int StartSeconds { get; set; }

    public required string Title { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>One viewer's resume position for one session (ADR-0025).</summary>
public sealed class ResumePositionRow
{
    /// <summary>A Twitch user id, or the reserved key of the signed-out viewer.</summary>
    public required string ViewerKey { get; set; }

    public required string SessionId { get; set; }

    public double PositionSeconds { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One recording one viewer has seen (ADR-0025).</summary>
public sealed class SeenRecordingRow
{
    /// <summary>A Twitch user id, or the reserved key of the signed-out viewer.</summary>
    public required string ViewerKey { get; set; }

    public required string SessionId { get; set; }

    public DateTimeOffset SeenAt { get; set; }
}

/// <summary>
/// A resume position from before viewing state was per person, waiting for the first signed-in
/// person to take it. Only the migration adds rows; the claim removes them all.
/// </summary>
public sealed class UnclaimedResumePositionRow
{
    public required string SessionId { get; set; }

    public double PositionSeconds { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>The single admin token, as Data Protection ciphertext. Never plaintext.</summary>
public sealed class AdminTokenRow
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    public required string Ciphertext { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>The single EventSub conduit this app owns.</summary>
public sealed class EventSubConduitRow
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    public required string ConduitId { get; set; }

    public required string ClientId { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
