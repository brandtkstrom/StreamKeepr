using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Infrastructure.Media;
using StreamKeepr.Infrastructure.Storage;
using static StreamKeepr.Tests.Storage.PlaylistTestData;

namespace StreamKeepr.Tests.Storage;

public sealed class RecordingTimelineCacheTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Channel = "channel";
    private const string DefaultId = "20260101T120000Z_1";
    private const int DefaultLeadIn = 5;

    private readonly TempDirectory _temp = new();
    private readonly ScriptedPartSource _source = new();
    private readonly RecordingLibrary _library =
        new(TimeProvider.System, NullLogger<RecordingLibrary>.Instance);

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Warm_query_for_an_unchanged_session_reads_no_playlist()
    {
        WritePart(1, Start, 10);
        WritePart(2, Start.AddSeconds(30), 10);
        using RecordingTimelineCache cache = CreateCache();

        RecordingTimeline cold = await GetAsync(cache, DefaultId);
        Assert.Equal(2, _source.Reads.Count);

        _source.Reset();
        RecordingTimeline warm = await GetAsync(cache, DefaultId);

        Assert.Empty(_source.Reads);
        AssertSame(cold, warm);
    }

    [Fact]
    public async Task Cached_timeline_matches_a_fresh_build()
    {
        WritePart(1, Start, 10);
        WritePart(2, Start.AddSeconds(30), 10);
        using RecordingTimelineCache cache = CreateCache();
        RecordingTimeline cached = await GetAsync(cache, DefaultId);
        RecordingTimeline warm = await GetAsync(cache, DefaultId);
        using RecordingTimelineCache fresh = CreateCache();
        RecordingTimeline rebuilt = await GetAsync(fresh, DefaultId);

        AssertSame(rebuilt, cached);
        AssertSame(rebuilt, warm);

        // Part 1 content starts DefaultLeadIn before its PDT; part 2 starts 20 s after part 1 ends.
        Assert.Equal(0, cached.MapToMedia(Start.AddSeconds(-DefaultLeadIn)));
        Assert.Equal(10, cached.MapToMedia(Start.AddSeconds(30 - DefaultLeadIn)));
        Assert.Null(cached.MapToMedia(Start.AddSeconds(20)));
        Assert.Equal(
            [new MediaGap(MediaGapKind.Unrecorded, 10 - DefaultLeadIn, 10, 20)],
            cached.MediaGaps);
    }

    [Fact]
    public async Task Growing_last_part_rereads_only_that_part()
    {
        WritePart(1, Start, 10);
        WritePart(2, Start.AddSeconds(30), 6, live: true);
        using RecordingTimelineCache cache = CreateCache();
        RecordingTimeline before = await GetAsync(cache, DefaultId, recording: true);
        Assert.Equal(16, before.MediaDuration);

        _source.Reset();
        WritePart(2, Start.AddSeconds(30), 12, live: true);
        RecordingTimeline after = await GetAsync(cache, DefaultId, recording: true);

        Assert.Equal([PartPath(2)], _source.Reads);
        Assert.Equal(22, after.MediaDuration);
        using RecordingTimelineCache fresh = CreateCache();
        AssertSame(await GetAsync(fresh, DefaultId), after);
    }

    [Fact]
    public async Task New_part_is_picked_up_without_rereading_earlier_parts()
    {
        WritePart(1, Start, 10);
        using RecordingTimelineCache cache = CreateCache();
        await GetAsync(cache, DefaultId, recording: true);

        _source.Reset();
        WritePart(2, Start.AddSeconds(30), 10);
        RecordingTimeline after = await GetAsync(cache, DefaultId, recording: true);

        Assert.Equal([PartPath(2)], _source.Reads);
        MediaGap gap = Assert.Single(after.MediaGaps);
        Assert.Equal(new MediaGap(MediaGapKind.Unrecorded, 10 - DefaultLeadIn, 10, 20), gap);
    }

    [Fact]
    public async Task Removed_part_is_dropped_without_any_read()
    {
        WritePart(1, Start, 10);
        WritePart(2, Start.AddSeconds(30), 10);
        using RecordingTimelineCache cache = CreateCache();
        await GetAsync(cache, DefaultId);

        _source.Reset();
        File.Delete(PartPath(2));
        RecordingTimeline after = await GetAsync(cache, DefaultId);

        Assert.Empty(_source.Reads);
        Assert.Empty(after.MediaGaps);
        Assert.Equal(10, after.MediaDuration);
    }

    [Fact]
    public async Task Replaced_part_is_reread()
    {
        WritePart(1, Start, 10);
        using RecordingTimelineCache cache = CreateCache();
        await GetAsync(cache, DefaultId);

        _source.Reset();
        WritePart(1, Start.AddSeconds(100), 14);
        RecordingTimeline after = await GetAsync(cache, DefaultId);

        Assert.Equal([PartPath(1)], _source.Reads);
        Assert.Equal(14, after.MediaDuration);
        Assert.NotNull(after.MapToMedia(Start.AddSeconds(100 - DefaultLeadIn)));
    }

    [Fact]
    public async Task Lead_in_changes_rebuild_the_timeline_without_playlist_reads()
    {
        RecordingSummary summary = Summary(DefaultId, recording: false);
        WritePart(1, Start, 10);
        var timing = new InMemorySessionTiming { DefaultLeadInSeconds = DefaultLeadIn };
        using RecordingTimelineCache cache = CreateCache(timing: timing);

        RecordingTimeline initial = (await cache.GetAsync(summary, CancellationToken.None)).Timeline;
        Assert.Equal(DefaultLeadIn, initial.LeadInSeconds);

        _source.Reset();
        timing.DefaultLeadInSeconds = 8;
        RecordingTimeline fromReader = (await cache.GetAsync(summary, CancellationToken.None)).Timeline;
        Assert.Empty(_source.Reads);
        Assert.Equal(8, fromReader.LeadInSeconds);
        Assert.Equal(0, fromReader.MapToMedia(Start.AddSeconds(-8)));

        // A stored lead-in overrides the reader's default, including an explicit 0-second lead-in.
        timing.StoredLeadIn[summary.Id] = 0;
        RecordingTimeline zeroLeadIn = (await cache.GetAsync(summary, CancellationToken.None)).Timeline;
        Assert.Empty(_source.Reads);
        Assert.Equal(0, zeroLeadIn.LeadInSeconds);
        Assert.Equal(0, zeroLeadIn.MapToMedia(Start));

        timing.StoredLeadIn[summary.Id] = 15;
        RecordingTimeline stored = (await cache.GetAsync(summary, CancellationToken.None)).Timeline;
        Assert.Empty(_source.Reads);
        Assert.Equal(15, stored.LeadInSeconds);
        Assert.Equal(0, stored.MapToMedia(Start.AddSeconds(-15)));
        Assert.Equal(4, timing.Reads);
    }

    [Fact]
    public async Task Appended_ad_breaks_appear_immediately_without_rereading_playlists()
    {
        RecordingSummary summary = Summary(DefaultId, recording: true);
        WritePart(1, Start.AddSeconds(DefaultLeadIn), 100, live: true);
        var timing = new InMemorySessionTiming { DefaultLeadInSeconds = DefaultLeadIn };
        using RecordingTimelineCache cache = CreateCache(timing: timing);

        RecordingTimeline before = (await cache.GetAsync(summary, CancellationToken.None)).Timeline;
        Assert.Empty(before.MediaGaps);

        _source.Reset();
        timing.AdBreaks.Add(new AdBreak(1, Start.AddSeconds(DefaultLeadIn + 30), 60));

        RecordingTimeline after = (await cache.GetAsync(summary, CancellationToken.None)).Timeline;
        Assert.Empty(_source.Reads);
        MediaGap gap = Assert.Single(after.MediaGaps);
        Assert.Equal(new MediaGap(MediaGapKind.AdBreak, 30, 30, 60), gap);
        Assert.Equal(2, after.Pieces.Count);
    }

    [Fact]
    public async Task Unreadable_part_is_left_out_and_retried_next_query()
    {
        WritePart(1, Start, 10);
        WritePart(2, Start.AddSeconds(30), 10);
        using RecordingTimelineCache cache = CreateCache();
        _source.ThrowOn(PartPath(2), new IOException("locked"));

        RecordingTimeline degraded = await GetAsync(cache, DefaultId);
        Assert.Equal(10, degraded.MediaDuration);

        _source.StopThrowing(PartPath(2));
        _source.Reset();
        RecordingTimeline recovered = await GetAsync(cache, DefaultId);

        Assert.Equal([PartPath(2)], _source.Reads);
        Assert.Equal(20, recovered.MediaDuration);
    }

    [Fact]
    public async Task A_part_that_is_not_whole_yet_is_retried_rather_than_placed()
    {
        WritePart(1, Start, 10);
        // FFmpeg renames a part into place only when whole, so a missing trailing line feed is a
        // write in progress: its truncated tail must not reach the timeline.
        File.WriteAllText(
            PartPath(2),
            LivePlaylist(10, "init.mp4", [Segment("seg.m4s", Start.AddSeconds(30).ToString("O"), 10)])[..^1]);
        using RecordingTimelineCache cache = CreateCache();

        RecordingTimeline first = await GetAsync(cache, DefaultId);
        _source.Reset();
        RecordingTimeline second = await GetAsync(cache, DefaultId);

        Assert.Equal(10, first.MediaDuration);
        Assert.Equal([PartPath(2)], _source.Reads);
        Assert.Equal(10, second.MediaDuration);

        WritePart(2, Start.AddSeconds(30), 10);
        RecordingTimeline completed = await GetAsync(cache, DefaultId);

        Assert.Equal(20, completed.MediaDuration);
    }

    [Fact]
    public async Task Malformed_part_is_left_out_and_not_reread_until_it_changes()
    {
        WritePart(1, Start, 10);
        File.WriteAllText(PartPath(2), "#EXTM3U\n#EXT-X-PROGRAM-DATE-TIME:not-a-date\n#EXTINF:6,\nseg.m4s\n");
        using RecordingTimelineCache cache = CreateCache();

        RecordingTimeline first = await GetAsync(cache, DefaultId);
        _source.Reset();
        RecordingTimeline second = await GetAsync(cache, DefaultId);

        Assert.Equal(10, first.MediaDuration);
        Assert.Empty(_source.Reads);
        AssertSame(first, second);

        WritePart(2, Start.AddSeconds(30), 10);
        RecordingTimeline fixedUp = await GetAsync(cache, DefaultId);

        Assert.Equal([PartPath(2)], _source.Reads);
        Assert.Equal(20, fixedUp.MediaDuration);
    }

    [Fact]
    public async Task Missing_directory_gives_empty_timeline_preserves_lead_in_and_evicts_entry()
    {
        RecordingSummary summary = Summary(DefaultId, recording: false);
        var timing = new InMemorySessionTiming { DefaultLeadInSeconds = DefaultLeadIn };
        timing.StoredLeadIn[summary.Id] = 14;
        using RecordingTimelineCache cache = CreateCache(timing: timing);

        RecordingTimelineResult missing = await cache.GetAsync(summary, CancellationToken.None);
        Assert.True(missing.IsPathValid);
        Assert.False(missing.Timeline.HasParts);
        Assert.Equal(14, missing.Timeline.LeadInSeconds);
        Assert.Equal(0, cache.EntryCount);

        WritePart(1, Start, 10);
        Assert.True((await cache.GetAsync(summary, CancellationToken.None)).IsPathValid);
        Assert.Equal(1, cache.EntryCount);

        Directory.Delete(SessionDirectory(DefaultId), recursive: true);
        RecordingTimelineResult deleted = await cache.GetAsync(summary, CancellationToken.None);
        Assert.True(deleted.IsPathValid);
        Assert.False(deleted.Timeline.HasParts);
        Assert.Equal(0, cache.EntryCount);
    }

    [Theory]
    [InlineData("../evil", DefaultId)]
    [InlineData("channel", "not-a-session-id")]
    public async Task Unsafe_channel_or_session_id_marks_path_invalid_without_reads_or_entry(
        string channel, string sessionId)
    {
        var timing = new InMemorySessionTiming { DefaultLeadInSeconds = DefaultLeadIn };
        using RecordingTimelineCache cache = CreateCache(timing: timing);
        RecordingSummary unsafeSummary = Summary(sessionId, recording: false) with { Channel = channel };

        RecordingTimelineResult result = await cache.GetAsync(unsafeSummary, CancellationToken.None);

        Assert.False(result.IsPathValid);
        Assert.False(result.Timeline.HasParts);
        Assert.Equal(0, result.Timeline.MediaDuration);
        Assert.Equal(DefaultLeadIn, result.Timeline.LeadInSeconds);
        Assert.Empty(_source.Reads);
        Assert.Equal(0, timing.Reads);
        Assert.Equal(0, cache.EntryCount);
    }

    [Fact]
    public async Task A_query_without_parts_still_reads_timing_once()
    {
        RecordingSummary summary = Summary(DefaultId, recording: false);
        Directory.CreateDirectory(SessionDirectory(DefaultId));
        var timing = new InMemorySessionTiming { DefaultLeadInSeconds = DefaultLeadIn };
        timing.StoredLeadIn[summary.Id] = 9;
        using RecordingTimelineCache cache = CreateCache(timing: timing);

        RecordingTimeline timeline = (await cache.GetAsync(summary, CancellationToken.None)).Timeline;

        Assert.False(timeline.HasParts);
        Assert.Equal(9, timeline.LeadInSeconds);
        Assert.Equal(1, timing.Reads);
        Assert.Equal(SessionDirectory(DefaultId), timing.LastScope?.Folder);
    }

    [Fact]
    public async Task Cache_is_bounded_and_evicts_the_least_recently_used_session()
    {
        const string a = "20260101T120000Z_1";
        const string b = "20260101T120000Z_2";
        const string c = "20260101T120000Z_3";
        using RecordingTimelineCache cache = CreateCache(maxEntries: 2);
        foreach (string id in new[] { a, b })
            WritePart(id, 1, Start, 10);

        await GetAsync(cache, a);
        await GetAsync(cache, b);
        await GetAsync(cache, a);
        WritePart(c, 1, Start, 10);
        await GetAsync(cache, c);

        Assert.Equal(2, cache.EntryCount);
        _source.Reset();
        await GetAsync(cache, a);
        Assert.Empty(_source.Reads);
        await GetAsync(cache, b);
        Assert.Single(_source.Reads);
    }

    [Fact]
    public async Task Sweep_evicts_sessions_that_left_the_library_or_stopped_recording()
    {
        const string gone = "20260101T120000Z_1";
        const string done = "20260101T120000Z_2";
        const string live = "20260101T120000Z_3";
        const string viewed = "20260101T120000Z_4";
        foreach (string id in new[] { gone, done, live, viewed })
            WritePart(id, 1, Start, 10);

        _library.Upsert(Summary(done, recording: false));
        _library.Upsert(Summary(live, recording: true));
        _library.Upsert(Summary(viewed, recording: false));
        using RecordingTimelineCache cache = CreateCache();
        await GetAsync(cache, gone, recording: true);
        await GetAsync(cache, done, recording: true);
        await GetAsync(cache, live, recording: true);
        await GetAsync(cache, viewed, recording: false);
        Assert.Equal(4, cache.EntryCount);

        cache.Sweep();

        // "viewed" was never cached as recording, so a finished session keeps its warm entry.
        Assert.Equal(2, cache.EntryCount);
        _source.Reset();
        await GetAsync(cache, live, recording: true);
        await GetAsync(cache, viewed, recording: false);
        Assert.Empty(_source.Reads);
    }

    [Fact]
    public async Task Library_change_triggers_a_sweep_until_disposed()
    {
        const string gone = "20260101T120000Z_1";
        WritePart(gone, 1, Start, 10);
        RecordingTimelineCache cache = CreateCache();
        await GetAsync(cache, gone, recording: true);

        _library.Upsert(Summary("20260101T120000Z_2", recording: false));
        Assert.Equal(0, cache.EntryCount);

        await GetAsync(cache, gone, recording: true);
        cache.Dispose();
        _library.Upsert(Summary("20260101T120000Z_3", recording: false));
        Assert.Equal(1, cache.EntryCount);
    }

    [Fact]
    public async Task Concurrent_cold_queries_share_one_build_and_never_see_a_partial_timeline()
    {
        WritePart(1, Start, 10);
        WritePart(2, Start.AddSeconds(30), 10);
        using RecordingTimelineCache cache = CreateCache();
        _source.BlockAll();

        Task<RecordingTimeline>[] queries = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => GetAsync(cache, DefaultId)))
            .ToArray();
        await _source.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(queries, query => Assert.False(query.IsCompleted));
        _source.Release.SetResult();
        RecordingTimeline[] results = await Task.WhenAll(queries);

        Assert.Equal(2, _source.Reads.Count);
        Assert.All(results, timeline => Assert.Equal(20, timeline.MediaDuration));
        Assert.All(results, timeline => AssertSame(results[0], timeline));
    }

    private RecordingTimelineCache CreateCache(
        int maxEntries = RecordingTimelineCache.DefaultMaxEntries,
        ISessionTimingReader? timing = null) =>
        new(
            _source,
            _library,
            timing ?? new InMemorySessionTiming { DefaultLeadInSeconds = DefaultLeadIn },
            Options.Create(new StorageOptions { RecordingsRoot = _temp.Path }),
            NullLogger<RecordingTimelineCache>.Instance,
            maxEntries);

    private async Task<RecordingTimeline> GetAsync(
        RecordingTimelineCache cache, string id, bool recording = false)
    {
        RecordingTimelineResult result = await cache.GetAsync(Summary(id, recording), CancellationToken.None);
        Assert.True(result.IsPathValid);
        return result.Timeline;
    }

    private string SessionDirectory(string id)
    {
        string directory = Path.Combine(_temp.Path, Channel, id);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private string PartPath(int part, string id = DefaultId) =>
        Path.Combine(SessionDirectory(id), PartFiles.Playlist(part));

    private void WritePart(int part, DateTimeOffset pdt, double seconds, bool live = false) =>
        WritePart(DefaultId, part, pdt, seconds, live);

    private void WritePart(string id, int part, DateTimeOffset pdt, double seconds, bool live = false)
    {
        string[][] segments = [Segment("seg.m4s", pdt.ToString("O"), seconds)];
        string text = live
            ? LivePlaylist(10, "init.mp4", segments)
            : Playlist(10, "init.mp4", segments);
        File.WriteAllText(PartPath(part, id), text);
    }

    private static RecordingSummary Summary(string id, bool recording) =>
        new(id, Channel, "t", "g", Start, null, recording, null, null, 1, 1, false, []);

    private static void AssertSame(RecordingTimeline expected, RecordingTimeline actual)
    {
        Assert.Equal(expected.StartedAt, actual.StartedAt);
        Assert.Equal(expected.LeadInSeconds, actual.LeadInSeconds);
        Assert.Equal(expected.MediaDuration, actual.MediaDuration);
        Assert.Equal(expected.HasParts, actual.HasParts);
        Assert.Equal(expected.Pieces, actual.Pieces);
        Assert.Equal(expected.MediaGaps, actual.MediaGaps);
        Assert.Equal(expected.WallRanges(0, double.MaxValue), actual.WallRanges(0, double.MaxValue));
        foreach (double offset in new[] { -10d, 0, 5, 12, 25, 31, 45, 60 })
        {
            DateTimeOffset at = Start.AddSeconds(offset);
            Assert.Equal(expected.MapToMedia(at), actual.MapToMedia(at));
            Assert.Equal(expected.SnapToMedia(at), actual.SnapToMedia(at));
        }
    }
}
