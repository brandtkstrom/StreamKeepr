namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// A session's chat timing, as a timeline needs it: how far the chat starts before the session's
/// first part (<see cref="LeadInSeconds"/>) and the advertisement breaks captured inside it.
/// </summary>
/// <param name="LeadInSeconds">Seconds of chat that precede the first part's media.</param>
/// <param name="AdBreaks">Captured advertisement breaks in play order.</param>
public readonly record struct SessionTiming(int LeadInSeconds, IReadOnlyList<AdBreak> AdBreaks);

/// <summary>
/// The one seam that answers a session's chat timing (ADR-0021). The app reads the record store;
/// tests answer from memory, so assembling a timeline needs neither a database nor its schema.
/// </summary>
public interface ISessionTimingReader
{
    /// <summary>
    /// The lead-in a session without a stored value gets, and the fallback a caller uses when no
    /// read is possible at all (a session whose scope cannot be built). It lives here so the rule
    /// has one place to change in.
    /// </summary>
    int DefaultLeadInSeconds { get; }

    /// <summary>
    /// The session's timing, read fresh: lead-in and ad breaks are never cached with the timeline
    /// because the chat side keeps writing to them while a session records.
    /// </summary>
    Task<SessionTiming> ReadAsync(SessionScope scope, CancellationToken ct);
}
