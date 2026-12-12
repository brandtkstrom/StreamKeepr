namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// The derived library projection of one session. Nothing here is stored in the manifest;
/// counts, duration, size, thumbnail presence, and chapters come from the session folder.
/// </summary>
public sealed record RecordingSummary(
    string Id,
    string Channel,
    string Title,
    string Game,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    bool IsRecording,
    double? DurationSeconds,
    long? SizeBytes,
    int PartCount,
    int SegmentCount,
    bool HasThumbnail,
    IReadOnlyList<Chapter> Chapters,
    bool HasChat = false,
    bool IsKept = false,
    /// <summary>
    /// The bare Twitch stream id of the broadcast, which is what a watch URL addresses. Empty on a
    /// summary that never learned one; such a recording is listed but has no <c>/r/{channel}/{streamId}</c>
    /// URL.
    /// </summary>
    string StreamId = "")
{
    public string PlaylistUrl => $"/media/{Channel}/{Id}/index.m3u8";

    /// <summary>The audio-only rendition's playlist; see <see cref="IAudioOnlyAvailability"/>.</summary>
    public string AudioOnlyPlaylistUrl => $"/media/{Channel}/{Id}/audio/index.m3u8";

    public string? ThumbnailUrl => HasThumbnail ? $"/media/{Channel}/{Id}/thumb.jpg" : null;

    /// <summary>
    /// The duration at <paramref name="now"/>: time since the start while recording (a live
    /// summary has no stored duration), otherwise the final duration, or 0 when unknown.
    /// </summary>
    public double DurationAt(DateTimeOffset now) => IsRecording
        ? Math.Max(0, (now - StartedAt).TotalSeconds)
        : DurationSeconds ?? 0;

    /// <summary>
    /// The wall-clock span at <paramref name="now"/>: time since the start while recording,
    /// otherwise <c>EndedAt - StartedAt</c> when recorded, or the media duration when unknown.
    /// </summary>
    public double WallDurationAt(DateTimeOffset now) => IsRecording
        ? Math.Max(0, (now - StartedAt).TotalSeconds)
        : EndedAt is { } endedAt
            ? Math.Max(0, (endedAt - StartedAt).TotalSeconds)
            : DurationSeconds ?? 0;
}
