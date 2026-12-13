namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// The start time a broadcast was recorded at, so a later observation of the same broadcast can be
/// recognised as the session already on disk rather than becoming a second one.
/// </summary>
/// <remarks>
/// A <c>stream.online</c> that carries no usable <c>started_at</c> falls back to the clock, and that
/// clock time is part of the derived session identity. Asking here first keeps the identity stable
/// across a reconnect, so the observation reopens the recording instead of adding another.
/// </remarks>
public interface IRecordedBroadcastStarts
{
    /// <returns>The recorded start time, or null when this broadcast has no session.</returns>
    Task<DateTimeOffset?> FindStartedAtAsync(string channel, string streamId, CancellationToken ct);
}
