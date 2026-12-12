using StreamKeepr.Domain;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// A session was refused because its broadcast already has one. A Twitch stream id names exactly
/// one broadcast, so <c>(Channel, StreamId)</c> is unique: a second row means an observation
/// arrived with a different start time for a stream that is already recorded, which is the
/// defensive <c>started_at</c> fallback firing rather than a second session. Refused before any
/// folder exists, so a refusal leaves nothing behind (<c>docs/plans/watch-url.md</c>).
/// </summary>
public sealed class DuplicateStreamSessionException : Exception
{
    public DuplicateStreamSessionException(Session session, string existingSessionId)
        : base($"Stream {session.StreamId} on channel {session.Channel} is already recorded by " +
               $"session {existingSessionId}; refusing to open session {session.Id}.")
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(existingSessionId);

        SessionId = session.Id;
        Channel = session.Channel;
        StreamId = session.StreamId;
        ExistingSessionId = existingSessionId;
    }

    /// <summary>The session that was refused.</summary>
    public string SessionId { get; }

    public string Channel { get; }

    /// <summary>The broadcast both sessions claim; the reason for the refusal.</summary>
    public string StreamId { get; }

    /// <summary>The session that already records <see cref="StreamId"/>.</summary>
    public string ExistingSessionId { get; }
}
