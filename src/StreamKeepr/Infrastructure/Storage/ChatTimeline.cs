namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// Maps between Twitch wall-clock timestamps and the stitched media timeline. Each part has its
/// own FFmpeg muxer-start PDT; the content at the part start aired roughly <c>leadIn</c> earlier.
/// </summary>
public sealed class ChatTimeline
{
    /// <summary>PDT and segment rounding make adjacent parts differ by well under a second.</summary>
    private const double MinPartGapSeconds = 1;

    private readonly IReadOnlyList<PartTiming> _parts;

    private ChatTimeline(IReadOnlyList<PartTiming> parts, double leadInSeconds)
    {
        _parts = parts;
        LeadInSeconds = leadInSeconds;
    }

    public double LeadInSeconds { get; }

    public bool HasParts => _parts.Count > 0;

    /// <summary>
    /// Stitches parsed parts, in part order, onto one media timeline. A part without a program
    /// date time still advances the media clock but cannot place chat, so it adds no timing.
    /// </summary>
    internal static ChatTimeline Create(IEnumerable<ParsedPart> orderedParts, double leadInSeconds)
    {
        ArgumentNullException.ThrowIfNull(orderedParts);
        var parts = new List<PartTiming>();
        double mediaStart = 0;
        foreach (ParsedPart part in orderedParts)
        {
            if (part.FirstProgramDateTime is { } start && part.Duration > 0)
            {
                parts.Add(new PartTiming(
                    part.Part,
                    start.AddSeconds(-leadInSeconds),
                    mediaStart,
                    part.Duration));
            }

            mediaStart += part.Duration;
        }

        return new ChatTimeline(parts, leadInSeconds);
    }

    internal static ChatTimeline Empty(double leadInSeconds) => new([], leadInSeconds);

    /// <summary>Maps a server or local wall-clock timestamp to the stitched media timeline.</summary>
    public double? MapToMedia(long atMs)
    {
        DateTimeOffset at = DateTimeOffset.FromUnixTimeMilliseconds(atMs);
        PartTiming? match = null;
        foreach (PartTiming part in _parts)
        {
            DateTimeOffset end = part.ContentStart.AddSeconds(part.Duration);
            if (at < part.ContentStart || at > end)
                continue;

            if (match is null || part.MediaStart < match.MediaStart)
                match = part;
        }

        if (match is null)
            return null;

        double media = match.MediaStart +
                       (at - match.ContentStart).TotalSeconds;
        return Clamp(media, match.MediaStart, match.MediaStart + match.Duration);
    }

    /// <summary>
    /// Maps a gap end to the media timeline. A time inside a part maps exactly; a time in the
    /// unrecorded stretch between parts maps to the next part's start, before the first part to
    /// its start, and after the last part to the recorded end. Messages must use
    /// <see cref="MapToMedia"/> instead, so they are never placed at a misleading boundary.
    /// </summary>
    public double? MapGapEndToMedia(long atMs)
    {
        if (_parts.Count == 0)
            return null;

        if (MapToMedia(atMs) is { } exact)
            return exact;

        DateTimeOffset at = DateTimeOffset.FromUnixTimeMilliseconds(atMs);
        PartTiming? next = _parts
            .Where(part => part.ContentStart > at)
            .MinBy(part => part.ContentStart);
        if (next is not null)
            return next.MediaStart;

        PartTiming last = _parts.MaxBy(part => part.MediaStart + part.Duration)!;
        return last.MediaStart + last.Duration;
    }

    /// <summary>Wall-clock ranges covering a media-time window, one per intersecting part.</summary>
    public IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)> WallRanges(
        double fromSec, double toSec)
    {
        var ranges = new List<(DateTimeOffset, DateTimeOffset)>();
        foreach (PartTiming part in _parts)
        {
            double start = Math.Max(fromSec, part.MediaStart);
            double end = Math.Min(toSec, part.MediaStart + part.Duration);
            if (end <= start)
                continue;

            ranges.Add((
                part.ContentStart.AddSeconds(start - part.MediaStart),
                part.ContentStart.AddSeconds(end - part.MediaStart)));
        }

        return ranges;
    }

    /// <summary>
    /// Unrecorded wall-clock time between consecutive parts. The stitched media timeline is
    /// contiguous, so each gap sits at one media point: the later part's start.
    /// </summary>
    public IReadOnlyList<(double MediaAt, double Seconds)> PartGaps()
    {
        var gaps = new List<(double, double)>();
        for (int i = 1; i < _parts.Count; i++)
        {
            PartTiming previous = _parts[i - 1];
            PartTiming next = _parts[i];
            double seconds = (next.ContentStart -
                              previous.ContentStart.AddSeconds(previous.Duration)).TotalSeconds;
            if (seconds >= MinPartGapSeconds)
                gaps.Add((next.MediaStart, seconds));
        }

        return gaps;
    }

    private static double Clamp(double value, double min, double max) =>
        Math.Min(Math.Max(value, min), max);

    /// <summary>One part playlist's parsed timing, independent of the lead-in.</summary>
    internal sealed record ParsedPart(int Part, DateTimeOffset? FirstProgramDateTime, double Duration);

    private sealed record PartTiming(
        int Part, DateTimeOffset ContentStart, double MediaStart, double Duration);
}
