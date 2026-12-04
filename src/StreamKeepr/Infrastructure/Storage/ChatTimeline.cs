namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// Thin chat-replay adapter over <see cref="RecordingTimeline"/> (ADR-0019, #428). Part timing,
/// unrecorded stretches, and ad-break splits all live in <see cref="RecordingTimeline"/>; this
/// type only translates those pieces and media gaps into chat-replay queries.
/// </summary>
public sealed class ChatTimeline
{
    private readonly RecordingTimeline _timeline;

    private ChatTimeline(RecordingTimeline timeline) => _timeline = timeline;

    public double LeadInSeconds => _timeline.LeadInSeconds;

    public bool HasParts => _timeline.HasParts;

    internal static ChatTimeline From(RecordingTimeline timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        return new ChatTimeline(timeline);
    }

    internal static ChatTimeline Create(
        IEnumerable<TimelinePart> orderedParts,
        double leadInSeconds,
        IEnumerable<AdBreak>? adBreaks = null) =>
        new(RecordingTimeline.Create(DateTimeOffset.UnixEpoch, leadInSeconds, orderedParts, adBreaks));

    internal static ChatTimeline Empty(double leadInSeconds) =>
        new(RecordingTimeline.Empty(DateTimeOffset.UnixEpoch, leadInSeconds));

    /// <summary>Maps a server or local wall-clock timestamp to the stitched media timeline.</summary>
    public double? MapToMedia(long atMs)
    {
        DateTimeOffset at = DateTimeOffset.FromUnixTimeMilliseconds(atMs);
        RecordingPiece? match = null;
        DateTimeOffset matchStart = default;

        foreach (RecordingPiece piece in _timeline.Pieces)
        {
            DateTimeOffset start = ContentStart(piece);
            DateTimeOffset end = start.AddSeconds(piece.Seconds);
            if (at < start || at > end)
                continue;

            if (match is null || piece.MediaStart < match.MediaStart)
            {
                match = piece;
                matchStart = start;
            }
        }

        if (match is null)
            return null;

        double media = match.MediaStart + (at - matchStart).TotalSeconds;
        return Clamp(media, match.MediaStart, match.MediaStart + match.Seconds);
    }

    /// <summary>
    /// Maps a gap end to the media timeline. A time inside a recorded piece maps exactly; a time
    /// inside a media gap maps to the next piece's start, before the first piece to its start,
    /// and after the last piece to the recorded end. Messages must use <see cref="MapToMedia"/>
    /// instead, so they are never placed at a misleading boundary.
    /// </summary>
    public double? MapGapEndToMedia(long atMs)
    {
        if (_timeline.Pieces.Count == 0)
            return null;

        if (MapToMedia(atMs) is { } exact)
            return exact;

        DateTimeOffset at = DateTimeOffset.FromUnixTimeMilliseconds(atMs);
        RecordingPiece? next = _timeline.Pieces
            .Where(piece => ContentStart(piece) > at)
            .MinBy(ContentStart);
        if (next is not null)
            return next.MediaStart;

        RecordingPiece last = _timeline.Pieces.MaxBy(piece => piece.MediaStart + piece.Seconds)!;
        return last.MediaStart + last.Seconds;
    }

    /// <summary>Wall-clock ranges covering a media-time window, one per intersecting piece.</summary>
    public IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)> WallRanges(
        double fromSec, double toSec)
    {
        var ranges = new List<(DateTimeOffset, DateTimeOffset)>();
        foreach (RecordingPiece piece in _timeline.Pieces)
        {
            double start = Math.Max(fromSec, piece.MediaStart);
            double end = Math.Min(toSec, piece.MediaStart + piece.Seconds);
            if (end <= start)
                continue;

            DateTimeOffset contentStart = ContentStart(piece);
            ranges.Add((
                contentStart.AddSeconds(start - piece.MediaStart),
                contentStart.AddSeconds(end - piece.MediaStart)));
        }

        return ranges;
    }

    /// <summary>
    /// Broadcast stretches missing from the media (unrecorded stretches between parts and skipped
    /// ad breaks inside a part). The stitched media timeline is contiguous, so each sits at one
    /// media point (<see cref="MediaGap.MediaAt"/>).
    /// </summary>
    public IReadOnlyList<(double MediaAt, double Seconds)> PartGaps() =>
        _timeline.MediaGaps.Select(gap => (gap.MediaAt, gap.Seconds)).ToList();

    private DateTimeOffset ContentStart(RecordingPiece piece) =>
        _timeline.StartedAt.AddSeconds(piece.WallStart);

    private static double Clamp(double value, double min, double max) =>
        Math.Min(Math.Max(value, min), max);
}
