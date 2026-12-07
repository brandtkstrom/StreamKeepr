namespace StreamKeepr.Infrastructure.Storage;

/// <summary>Why a stretch of the broadcast is missing from a session's media (ADR-0019).</summary>
public enum MediaGapKind
{
    /// <summary>Unrecorded time between consecutive parts.</summary>
    Unrecorded,

    /// <summary>A Twitch advertisement break Streamlink skipped inside a part.</summary>
    AdBreak,
}

/// <summary>One part playlist's parsed timing, independent of the lead-in.</summary>
public sealed record TimelinePart(int Part, DateTimeOffset? FirstProgramDateTime, double Duration);

/// <summary>One Streamlink advertisement-break notice captured during a part (ADR-0019).</summary>
public sealed record AdBreak(int Part, DateTimeOffset DetectedAt, double AnnouncedSeconds);

/// <summary>
/// One contiguous recorded stretch mapping wall-clock seconds since <c>session.StartedAt</c> to
/// media seconds.
/// </summary>
public sealed record RecordingPiece(double WallStart, double MediaStart, double Seconds);

/// <summary>
/// A stretch of broadcast missing from the session's media: zero width on the media timeline
/// (<see cref="MediaAt"/>) and <see cref="Seconds"/> wide on the wall-clock viewer chart.
/// </summary>
public sealed record MediaGap(
    MediaGapKind Kind,
    double WallStart,
    double MediaAt,
    double Seconds);

/// <summary>
/// Pure mapping between wall clock and media time for one session (session-store contract §7.4,
/// ADR-0019). Derives recorded pieces and media gaps from parsed parts, lead-in, session start,
/// and captured ad breaks.
/// </summary>
public sealed class RecordingTimeline
{
    /// <summary>
    /// PDT and segment rounding make adjacent parts differ by well under a second; only an
    /// unrecorded stretch strictly longer than this counts as a media gap.
    /// </summary>
    public const double MinUnrecordedGapSeconds = 1.0;

    private RecordingTimeline(
        DateTimeOffset startedAt,
        double leadInSeconds,
        double mediaDuration,
        IReadOnlyList<RecordingPiece> pieces,
        IReadOnlyList<MediaGap> mediaGaps)
    {
        StartedAt = startedAt;
        LeadInSeconds = leadInSeconds;
        MediaDuration = mediaDuration;
        Pieces = pieces;
        MediaGaps = mediaGaps;
    }

    public DateTimeOffset StartedAt { get; }

    public double LeadInSeconds { get; }

    public double MediaDuration { get; }

    public IReadOnlyList<RecordingPiece> Pieces { get; }

    public IReadOnlyList<MediaGap> MediaGaps { get; }

    public bool HasParts => Pieces.Count > 0;

    public static RecordingTimeline Empty(DateTimeOffset startedAt, double leadInSeconds) =>
        new(startedAt, leadInSeconds, 0, [], []);

    /// <summary>
    /// Builds the timeline from parts in ascending part order and optional ad breaks.
    /// A part without a program date time still advances media time but adds no piece, and no
    /// unrecorded gap is inferred on either side of it. Ad breaks for parts without a PDT or
    /// without media are dropped.
    /// </summary>
    public static RecordingTimeline Create(
        DateTimeOffset startedAt,
        double leadInSeconds,
        IEnumerable<TimelinePart> orderedParts,
        IEnumerable<AdBreak>? adBreaks = null)
    {
        ArgumentNullException.ThrowIfNull(orderedParts);

        Dictionary<int, List<AdBreak>>? breaksByPart = GroupAdBreaks(adBreaks);

        var pieces = new List<RecordingPiece>();
        var gaps = new List<MediaGap>();
        double mediaStart = 0;
        double? previousWallEnd = null;

        foreach (TimelinePart part in orderedParts)
        {
            if (part.Duration <= 0)
                continue;

            if (part.FirstProgramDateTime is not { } firstPdt)
            {
                // Advances media time, adds no piece, and breaks adjacency so no gap is inferred
                // on either side of it.
                mediaStart += part.Duration;
                previousWallEnd = null;
                continue;
            }

            double partWallStart = (firstPdt.AddSeconds(-leadInSeconds) - startedAt).TotalSeconds;

            if (previousWallEnd is { } prevEnd)
            {
                double unrecordedSeconds = partWallStart - prevEnd;
                if (unrecordedSeconds > MinUnrecordedGapSeconds)
                {
                    gaps.Add(new MediaGap(
                        MediaGapKind.Unrecorded,
                        prevEnd,
                        mediaStart,
                        unrecordedSeconds));
                }
            }

            double currentWall = partWallStart;
            double cursorOffset = 0;
            double earlierAdSeconds = 0;

            if (breaksByPart is not null && breaksByPart.TryGetValue(part.Part, out List<AdBreak>? partBreaks))
            {
                foreach (AdBreak adBreak in partBreaks)
                {
                    double rawOffset = (adBreak.DetectedAt - firstPdt).TotalSeconds - earlierAdSeconds;
                    double offset = Math.Clamp(rawOffset, cursorOffset, part.Duration);

                    double beforeLength = offset - cursorOffset;
                    if (beforeLength > 0)
                    {
                        pieces.Add(new RecordingPiece(currentWall, mediaStart + cursorOffset, beforeLength));
                        currentWall += beforeLength;
                        cursorOffset = offset;
                    }

                    gaps.Add(new MediaGap(
                        MediaGapKind.AdBreak,
                        currentWall,
                        mediaStart + cursorOffset,
                        adBreak.AnnouncedSeconds));
                    currentWall += adBreak.AnnouncedSeconds;
                    earlierAdSeconds += adBreak.AnnouncedSeconds;
                }
            }

            double remaining = part.Duration - cursorOffset;
            if (remaining > 0)
            {
                pieces.Add(new RecordingPiece(currentWall, mediaStart + cursorOffset, remaining));
                currentWall += remaining;
            }

            previousWallEnd = currentWall;
            mediaStart += part.Duration;
        }

        return new RecordingTimeline(startedAt, leadInSeconds, mediaStart, pieces, gaps);
    }

    /// <summary>Maps a server or local wall-clock timestamp to the stitched media timeline.</summary>
    public double? MapToMedia(long atMs)
    {
        DateTimeOffset at = DateTimeOffset.FromUnixTimeMilliseconds(atMs);
        RecordingPiece? match = null;
        DateTimeOffset matchStart = default;

        foreach (RecordingPiece piece in Pieces)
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
        return Math.Clamp(media, match.MediaStart, match.MediaStart + match.Seconds);
    }

    /// <summary>
    /// Maps a chat gap end to the media timeline. A time inside a recorded piece maps exactly; a
    /// time inside a media gap maps to the next piece's start, before the first piece to its start,
    /// and after the last piece to the recorded end. Messages must use <see cref="MapToMedia"/>
    /// instead, so they are never placed at a misleading boundary.
    /// </summary>
    public double? MapGapEndToMedia(long atMs)
    {
        if (Pieces.Count == 0)
            return null;

        if (MapToMedia(atMs) is { } exact)
            return exact;

        DateTimeOffset at = DateTimeOffset.FromUnixTimeMilliseconds(atMs);
        RecordingPiece? next = Pieces
            .Where(piece => ContentStart(piece) > at)
            .MinBy(ContentStart);
        if (next is not null)
            return next.MediaStart;

        RecordingPiece last = Pieces.MaxBy(piece => piece.MediaStart + piece.Seconds)!;
        return last.MediaStart + last.Seconds;
    }

    /// <summary>Wall-clock ranges covering a media-time window, one per intersecting piece.</summary>
    public IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)> WallRanges(
        double fromSec, double toSec)
    {
        var ranges = new List<(DateTimeOffset, DateTimeOffset)>();
        foreach (RecordingPiece piece in Pieces)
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

    private DateTimeOffset ContentStart(RecordingPiece piece) =>
        StartedAt.AddSeconds(piece.WallStart);

    private static Dictionary<int, List<AdBreak>>? GroupAdBreaks(IEnumerable<AdBreak>? adBreaks)
    {
        if (adBreaks is null)
            return null;

        Dictionary<int, List<AdBreak>>? grouped = null;
        foreach (AdBreak adBreak in adBreaks)
        {
            if (!double.IsFinite(adBreak.AnnouncedSeconds) || adBreak.AnnouncedSeconds <= 0)
                continue;

            grouped ??= [];
            if (!grouped.TryGetValue(adBreak.Part, out List<AdBreak>? list))
            {
                list = [];
                grouped[adBreak.Part] = list;
            }

            list.Add(adBreak);
        }

        if (grouped is not null)
        {
            foreach (List<AdBreak> list in grouped.Values)
                list.Sort((left, right) => left.DetectedAt.CompareTo(right.DetectedAt));
        }

        return grouped;
    }
}
