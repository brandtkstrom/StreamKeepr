using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Storage;

public sealed class RecordingTimelineTests
{
    private static readonly DateTimeOffset StartedAt =
        new(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Single_part_produces_one_piece_and_no_gaps()
    {
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 12,
            [new TimelinePart(1, StartedAt.AddSeconds(12), 60)]);

        Assert.Equal(60, timeline.MediaDuration);
        Assert.Single(timeline.Pieces);
        Assert.Equal(new RecordingPiece(0, 0, 60), timeline.Pieces[0]);
        Assert.Empty(timeline.MediaGaps);
    }

    [Fact]
    public void Exactly_one_second_between_parts_is_not_a_gap()
    {
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 12,
            [
                new TimelinePart(1, StartedAt.AddSeconds(12), 60),
                new TimelinePart(2, StartedAt.AddSeconds(12 + 60 + 1.0), 40),
            ]);

        Assert.Equal(100, timeline.MediaDuration);
        Assert.Equal(2, timeline.Pieces.Count);
        Assert.Equal(new RecordingPiece(0, 0, 60), timeline.Pieces[0]);
        Assert.Equal(new RecordingPiece(61, 60, 40), timeline.Pieces[1]);
        Assert.Empty(timeline.MediaGaps);
    }

    [Fact]
    public void More_than_one_second_between_parts_produces_an_unrecorded_gap()
    {
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 12,
            [
                new TimelinePart(1, StartedAt.AddSeconds(12), 60),
                new TimelinePart(2, StartedAt.AddSeconds(12 + 60 + 1.1), 40),
            ]);

        Assert.Equal(100, timeline.MediaDuration);
        Assert.Equal(2, timeline.Pieces.Count);
        Assert.Equal(new RecordingPiece(0, 0, 60), timeline.Pieces[0]);
        Assert.Equal(61.1, timeline.Pieces[1].WallStart, precision: 6);
        Assert.Equal(60, timeline.Pieces[1].MediaStart);
        Assert.Equal(40, timeline.Pieces[1].Seconds);

        MediaGap gap = Assert.Single(timeline.MediaGaps);
        Assert.Equal(MediaGapKind.Unrecorded, gap.Kind);
        Assert.Equal(60, gap.WallStart, precision: 6);
        Assert.Equal(60, gap.MediaAt, precision: 6);
        Assert.Equal(1.1, gap.Seconds, precision: 6);
    }

    [Fact]
    public void Part_without_pdt_advances_media_time_without_adding_a_piece_or_inferring_gaps()
    {
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 12,
            [
                new TimelinePart(1, StartedAt.AddSeconds(12), 60),
                new TimelinePart(2, FirstProgramDateTime: null, 30),
                new TimelinePart(3, StartedAt.AddSeconds(12 + 200), 40),
            ]);

        Assert.Equal(130, timeline.MediaDuration);
        Assert.Equal(2, timeline.Pieces.Count);
        Assert.Equal(new RecordingPiece(0, 0, 60), timeline.Pieces[0]);
        Assert.Equal(new RecordingPiece(200, 90, 40), timeline.Pieces[1]);
        Assert.Empty(timeline.MediaGaps);
    }

    [Fact]
    public void Lead_in_shifts_piece_wall_start_earlier()
    {
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 10,
            [new TimelinePart(1, StartedAt.AddSeconds(25), 60)]);

        RecordingPiece piece = Assert.Single(timeline.Pieces);
        Assert.Equal(15, piece.WallStart);
        Assert.Equal(0, piece.MediaStart);
        Assert.Equal(60, piece.Seconds);
        // Uncovered stretch before the first piece is not a media gap.
        Assert.Empty(timeline.MediaGaps);
    }

    [Fact]
    public void Growing_last_part_reports_no_trailing_gap()
    {
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 12,
            [
                new TimelinePart(1, StartedAt.AddSeconds(12), 60),
                new TimelinePart(2, StartedAt.AddSeconds(12 + 90), 14),
            ]);

        Assert.Equal(74, timeline.MediaDuration);
        Assert.Equal(2, timeline.Pieces.Count);
        Assert.Equal(new RecordingPiece(90, 60, 14), timeline.Pieces[1]);
        MediaGap gap = Assert.Single(timeline.MediaGaps);
        Assert.Equal(MediaGapKind.Unrecorded, gap.Kind);
        Assert.Equal(60, gap.WallStart);
        Assert.Equal(60, gap.MediaAt);
        Assert.Equal(30, gap.Seconds);
    }

    [Fact]
    public void Empty_and_zero_duration_parts_produce_an_empty_timeline()
    {
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 12,
            [new TimelinePart(1, StartedAt.AddSeconds(12), 0)]);

        Assert.Equal(0, timeline.MediaDuration);
        Assert.Empty(timeline.Pieces);
        Assert.Empty(timeline.MediaGaps);
        Assert.False(timeline.HasParts);
    }

    [Fact]
    public void One_ad_break_splits_the_piece_and_advances_the_wall_clock()
    {
        DateTimeOffset part1Pdt = StartedAt.AddSeconds(12);
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 12,
            [new TimelinePart(1, part1Pdt, 100)],
            [new AdBreak(1, part1Pdt.AddSeconds(30), 60)]);

        Assert.Equal(100, timeline.MediaDuration);
        Assert.Equal(
            [
                new RecordingPiece(0, 0, 30),
                new RecordingPiece(90, 30, 70),
            ],
            timeline.Pieces);

        MediaGap gap = Assert.Single(timeline.MediaGaps);
        Assert.Equal(new MediaGap(MediaGapKind.AdBreak, 30, 30, 60), gap);
    }

    [Fact]
    public void Two_ad_breaks_in_one_part_subtract_earlier_announced_seconds()
    {
        DateTimeOffset part1Pdt = StartedAt.AddSeconds(12);
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 12,
            [new TimelinePart(1, part1Pdt, 100)],
            [
                new AdBreak(1, part1Pdt.AddSeconds(30), 60),
                new AdBreak(1, part1Pdt.AddSeconds(120), 30),
            ]);

        Assert.Equal(
            [
                new RecordingPiece(0, 0, 30),
                new RecordingPiece(90, 30, 30),
                new RecordingPiece(150, 60, 40),
            ],
            timeline.Pieces);
        Assert.Equal(
            [
                new MediaGap(MediaGapKind.AdBreak, 30, 30, 60),
                new MediaGap(MediaGapKind.AdBreak, 120, 60, 30),
            ],
            timeline.MediaGaps);
    }

    [Fact]
    public void Ad_break_offsets_clamp_to_part_bounds()
    {
        DateTimeOffset part1Pdt = StartedAt.AddSeconds(12);
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 12,
            [new TimelinePart(1, part1Pdt, 60)],
            [
                new AdBreak(1, part1Pdt.AddSeconds(-5), 30),
                new AdBreak(1, part1Pdt.AddSeconds(200), 45),
            ]);

        RecordingPiece piece = Assert.Single(timeline.Pieces);
        Assert.Equal(new RecordingPiece(30, 0, 60), piece);
        Assert.Equal(
            [
                new MediaGap(MediaGapKind.AdBreak, 0, 0, 30),
                new MediaGap(MediaGapKind.AdBreak, 90, 60, 45),
            ],
            timeline.MediaGaps);
    }

    [Fact]
    public void Ad_breaks_for_parts_without_pdt_or_media_are_dropped()
    {
        DateTimeOffset part1Pdt = StartedAt.AddSeconds(12);
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 12,
            [
                new TimelinePart(1, part1Pdt, 60),
                new TimelinePart(2, FirstProgramDateTime: null, 30),
                new TimelinePart(3, part1Pdt.AddSeconds(200), 0),
            ],
            [
                new AdBreak(2, part1Pdt.AddSeconds(70), 30),
                new AdBreak(3, part1Pdt.AddSeconds(205), 30),
                new AdBreak(9, part1Pdt.AddSeconds(10), 30),
            ]);

        Assert.Single(timeline.Pieces);
        Assert.Empty(timeline.MediaGaps);
    }

    [Fact]
    public void Unrecorded_gap_after_a_part_with_an_ad_break_accounts_for_ad_wall_time()
    {
        DateTimeOffset part1Pdt = StartedAt.AddSeconds(12);
        // Part 1 has 60s media + 30s ad break = 90s wall span (0..90).
        // Part 2 starts at wall 150s -> 60s unrecorded stretch between them.
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 12,
            [
                new TimelinePart(1, part1Pdt, 60),
                new TimelinePart(2, part1Pdt.AddSeconds(150), 60),
            ],
            [new AdBreak(1, part1Pdt.AddSeconds(25), 30)]);

        Assert.Equal(
            [
                new RecordingPiece(0, 0, 25),
                new RecordingPiece(55, 25, 35),
                new RecordingPiece(150, 60, 60),
            ],
            timeline.Pieces);
        Assert.Equal(
            [
                new MediaGap(MediaGapKind.AdBreak, 25, 25, 30),
                new MediaGap(MediaGapKind.Unrecorded, 90, 60, 60),
            ],
            timeline.MediaGaps);
    }

    [Fact]
    public void MapToMedia_maps_interiors_boundaries_omits_gaps_and_prefers_earliest_overlap()
    {
        DateTimeOffset pdt1 = StartedAt.AddSeconds(10);
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 10,
            [
                new TimelinePart(1, pdt1, 30),
                // Overlaps part 1 on wall 20..30s -> part 1 (MediaStart 0) wins over part 2 (MediaStart 30).
                new TimelinePart(2, pdt1.AddSeconds(20), 30),
                // Starts at wall 80s -> unrecorded gap on wall 50..80s.
                new TimelinePart(3, pdt1.AddSeconds(80), 20),
            ]);

        Assert.Null(timeline.MapToMedia(StartedAt.AddSeconds(-1).ToUnixTimeMilliseconds()));
        Assert.Equal(0, timeline.MapToMedia(StartedAt.ToUnixTimeMilliseconds()));
        Assert.Equal(25, timeline.MapToMedia(StartedAt.AddSeconds(25).ToUnixTimeMilliseconds()));
        Assert.Equal(45, timeline.MapToMedia(StartedAt.AddSeconds(35).ToUnixTimeMilliseconds()));
        Assert.Null(timeline.MapToMedia(StartedAt.AddSeconds(65).ToUnixTimeMilliseconds()));
        Assert.Equal(60, timeline.MapToMedia(StartedAt.AddSeconds(80).ToUnixTimeMilliseconds()));
        Assert.Equal(80, timeline.MapToMedia(StartedAt.AddSeconds(100).ToUnixTimeMilliseconds()));
        Assert.Null(timeline.MapToMedia(StartedAt.AddSeconds(101).ToUnixTimeMilliseconds()));
    }

    [Fact]
    public void MapGapEndToMedia_snaps_outside_and_in_gap_times_and_returns_null_when_empty()
    {
        RecordingTimeline empty = RecordingTimeline.Empty(StartedAt, leadInSeconds: 5);
        Assert.Null(empty.MapGapEndToMedia(StartedAt.ToUnixTimeMilliseconds()));

        DateTimeOffset pdt1 = StartedAt.AddSeconds(5);
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 5,
            [
                new TimelinePart(1, pdt1, 20),
                new TimelinePart(2, pdt1.AddSeconds(50), 30),
            ]);

        Assert.Equal(0, timeline.MapGapEndToMedia(StartedAt.AddSeconds(-10).ToUnixTimeMilliseconds()));
        Assert.Equal(12, timeline.MapGapEndToMedia(StartedAt.AddSeconds(12).ToUnixTimeMilliseconds()));
        Assert.Equal(20, timeline.MapGapEndToMedia(StartedAt.AddSeconds(35).ToUnixTimeMilliseconds()));
        Assert.Equal(50, timeline.MapGapEndToMedia(StartedAt.AddSeconds(200).ToUnixTimeMilliseconds()));
    }

    [Fact]
    public void WallRanges_returns_one_range_per_intersecting_piece()
    {
        DateTimeOffset pdt1 = StartedAt.AddSeconds(12);
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 12,
            [
                new TimelinePart(1, pdt1, 30),
                new TimelinePart(2, pdt1.AddSeconds(90), 40),
            ]);

        IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)> ranges = timeline.WallRanges(10, 45);

        Assert.Equal(
            [
                (StartedAt.AddSeconds(10), StartedAt.AddSeconds(30)),
                (StartedAt.AddSeconds(90), StartedAt.AddSeconds(105)),
            ],
            ranges);
        Assert.Empty(timeline.WallRanges(70, 90));
        Assert.Empty(timeline.WallRanges(15, 15));
    }
}
