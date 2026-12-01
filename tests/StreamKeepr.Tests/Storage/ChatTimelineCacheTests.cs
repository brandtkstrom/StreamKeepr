using Microsoft.Extensions.Logging.Abstractions;
using StreamKeepr.Infrastructure.Media;
using StreamKeepr.Infrastructure.Storage;
using static StreamKeepr.Tests.Storage.PlaylistTestData;

namespace StreamKeepr.Tests.Storage;

public sealed class ChatTimelineCacheTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private const double LeadIn = 5;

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
        using ChatTimelineCache cache = CreateCache();

        ChatTimeline cold = await GetAsync(cache, "s1");
        Assert.Equal(2, _source.Reads.Count);

        _source.Reset();
        ChatTimeline warm = await GetAsync(cache, "s1");

        Assert.Empty(_source.Reads);
        Assert.Same(cold, warm);
    }

    [Fact]
    public async Task Cached_timeline_matches_a_fresh_build()
    {
        WritePart(1, Start, 10);
        WritePart(2, Start.AddSeconds(30), 10);
        using ChatTimelineCache cache = CreateCache();
        ChatTimeline cached = await GetAsync(cache, "s1");
        ChatTimeline warm = await GetAsync(cache, "s1");
        using ChatTimelineCache fresh = CreateCache();
        ChatTimeline rebuilt = await GetAsync(fresh, "s1");

        AssertSame(rebuilt, cached);
        AssertSame(rebuilt, warm);

        // Part 1 content starts LeadIn before its PDT; part 2 starts 20 s after part 1 ends.
        Assert.Equal(0, cached.MapToMedia(Start.AddSeconds(-LeadIn).ToUnixTimeMilliseconds()));
        Assert.Equal(10, cached.MapToMedia(Start.AddSeconds(30 - LeadIn).ToUnixTimeMilliseconds()));
        Assert.Null(cached.MapToMedia(Start.AddSeconds(20).ToUnixTimeMilliseconds()));
        Assert.Equal([(10d, 20d)], cached.PartGaps());
    }

    [Fact]
    public async Task Growing_last_part_rereads_only_that_part()
    {
        WritePart(1, Start, 10);
        WritePart(2, Start.AddSeconds(30), 6, live: true);
        using ChatTimelineCache cache = CreateCache();
        ChatTimeline before = await GetAsync(cache, "s1", recording: true);
        Assert.Equal(16, Duration(before));

        _source.Reset();
        WritePart(2, Start.AddSeconds(30), 12, live: true);
        ChatTimeline after = await GetAsync(cache, "s1", recording: true);

        Assert.Equal([PartPath(2)], _source.Reads);
        Assert.Equal(22, Duration(after));
        using ChatTimelineCache fresh = CreateCache();
        AssertSame(await GetAsync(fresh, "s1"), after);
    }

    [Fact]
    public async Task New_part_is_picked_up_without_rereading_earlier_parts()
    {
        WritePart(1, Start, 10);
        using ChatTimelineCache cache = CreateCache();
        await GetAsync(cache, "s1", recording: true);

        _source.Reset();
        WritePart(2, Start.AddSeconds(30), 10);
        ChatTimeline after = await GetAsync(cache, "s1", recording: true);

        Assert.Equal([PartPath(2)], _source.Reads);
        Assert.Equal([(10d, 20d)], after.PartGaps());
    }

    [Fact]
    public async Task Removed_part_is_dropped_without_any_read()
    {
        WritePart(1, Start, 10);
        WritePart(2, Start.AddSeconds(30), 10);
        using ChatTimelineCache cache = CreateCache();
        await GetAsync(cache, "s1");

        _source.Reset();
        File.Delete(PartPath(2));
        ChatTimeline after = await GetAsync(cache, "s1");

        Assert.Empty(_source.Reads);
        Assert.Empty(after.PartGaps());
        Assert.Equal(10, Duration(after));
    }

    [Fact]
    public async Task Replaced_part_is_reread()
    {
        WritePart(1, Start, 10);
        using ChatTimelineCache cache = CreateCache();
        await GetAsync(cache, "s1");

        _source.Reset();
        WritePart(1, Start.AddSeconds(100), 14);
        ChatTimeline after = await GetAsync(cache, "s1");

        Assert.Equal([PartPath(1)], _source.Reads);
        Assert.Equal(14, Duration(after));
        Assert.NotNull(after.MapToMedia(Start.AddSeconds(100 - LeadIn).ToUnixTimeMilliseconds()));
    }

    [Fact]
    public async Task Changed_lead_in_rebuilds_the_timeline_without_reads()
    {
        WritePart(1, Start, 10);
        using ChatTimelineCache cache = CreateCache();
        await GetAsync(cache, "s1", leadIn: 5);

        _source.Reset();
        ChatTimeline after = await GetAsync(cache, "s1", leadIn: 8);

        Assert.Empty(_source.Reads);
        Assert.Equal(8, after.LeadInSeconds);
        Assert.Equal(0, after.MapToMedia(Start.AddSeconds(-8).ToUnixTimeMilliseconds()));
    }

    [Fact]
    public async Task Unreadable_part_is_left_out_and_retried_next_query()
    {
        WritePart(1, Start, 10);
        WritePart(2, Start.AddSeconds(30), 10);
        using ChatTimelineCache cache = CreateCache();
        _source.ThrowOn(PartPath(2), new IOException("locked"));

        ChatTimeline degraded = await GetAsync(cache, "s1");
        Assert.Equal(10, Duration(degraded));

        _source.StopThrowing(PartPath(2));
        _source.Reset();
        ChatTimeline recovered = await GetAsync(cache, "s1");

        Assert.Equal([PartPath(2)], _source.Reads);
        Assert.Equal(20, Duration(recovered));
    }

    [Fact]
    public async Task Malformed_part_is_left_out_and_not_reread_until_it_changes()
    {
        WritePart(1, Start, 10);
        File.WriteAllText(PartPath(2), "#EXTM3U\n#EXT-X-PROGRAM-DATE-TIME:not-a-date\n#EXTINF:6,\nseg.m4s\n");
        using ChatTimelineCache cache = CreateCache();

        ChatTimeline first = await GetAsync(cache, "s1");
        _source.Reset();
        ChatTimeline second = await GetAsync(cache, "s1");

        Assert.Equal(10, Duration(first));
        Assert.Empty(_source.Reads);
        Assert.Same(first, second);

        WritePart(2, Start.AddSeconds(30), 10);
        ChatTimeline fixedUp = await GetAsync(cache, "s1");

        Assert.Equal([PartPath(2)], _source.Reads);
        Assert.Equal(20, Duration(fixedUp));
    }

    [Fact]
    public async Task Missing_directory_gives_an_empty_timeline_and_no_entry()
    {
        using ChatTimelineCache cache = CreateCache();

        ChatTimeline timeline = await cache.GetAsync(
            "s1", Path.Combine(_temp.Path, "absent"), LeadIn, isRecording: false, CancellationToken.None);

        Assert.False(timeline.HasParts);
        Assert.Equal(0, cache.EntryCount);
    }

    [Fact]
    public async Task Cache_is_bounded_and_evicts_the_least_recently_used_session()
    {
        using ChatTimelineCache cache = CreateCache(maxEntries: 2);
        foreach (string id in new[] { "a", "b" })
            WritePart(id, 1, Start, 10);

        await GetAsync(cache, "a");
        await GetAsync(cache, "b");
        await GetAsync(cache, "a");
        WritePart("c", 1, Start, 10);
        await GetAsync(cache, "c");

        Assert.Equal(2, cache.EntryCount);
        _source.Reset();
        await GetAsync(cache, "a");
        Assert.Empty(_source.Reads);
        await GetAsync(cache, "b");
        Assert.Single(_source.Reads);
    }

    [Fact]
    public async Task Sweep_evicts_sessions_that_left_the_library_or_stopped_recording()
    {
        WritePart("gone", 1, Start, 10);
        WritePart("done", 1, Start, 10);
        WritePart("live", 1, Start, 10);
        WritePart("viewed", 1, Start, 10);
        _library.Upsert(Summary("done", recording: false));
        _library.Upsert(Summary("live", recording: true));
        _library.Upsert(Summary("viewed", recording: false));
        using ChatTimelineCache cache = CreateCache();
        await GetAsync(cache, "gone", recording: true);
        await GetAsync(cache, "done", recording: true);
        await GetAsync(cache, "live", recording: true);
        await GetAsync(cache, "viewed", recording: false);
        Assert.Equal(4, cache.EntryCount);

        cache.Sweep();

        // "viewed" was never cached as recording, so a finished session keeps its warm entry.
        Assert.Equal(2, cache.EntryCount);
        _source.Reset();
        await GetAsync(cache, "live", recording: true);
        await GetAsync(cache, "viewed", recording: false);
        Assert.Empty(_source.Reads);
    }

    [Fact]
    public async Task Library_change_triggers_a_sweep_until_disposed()
    {
        WritePart("gone", 1, Start, 10);
        ChatTimelineCache cache = CreateCache();
        await GetAsync(cache, "gone", recording: true);

        _library.Upsert(Summary("other", recording: false));
        Assert.Equal(0, cache.EntryCount);

        await GetAsync(cache, "gone", recording: true);
        cache.Dispose();
        _library.Upsert(Summary("other2", recording: false));
        Assert.Equal(1, cache.EntryCount);
    }

    [Fact]
    public async Task Concurrent_cold_queries_share_one_build_and_never_see_a_partial_timeline()
    {
        WritePart(1, Start, 10);
        WritePart(2, Start.AddSeconds(30), 10);
        using ChatTimelineCache cache = CreateCache();
        _source.BlockAll();

        Task<ChatTimeline>[] queries = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => GetAsync(cache, "s1")))
            .ToArray();
        await _source.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(queries, query => Assert.False(query.IsCompleted));
        _source.Release.SetResult();
        ChatTimeline[] results = await Task.WhenAll(queries);

        Assert.Equal(2, _source.Reads.Count);
        Assert.All(results, timeline => Assert.Equal(20, Duration(timeline)));
        Assert.All(results, timeline => Assert.Same(results[0], timeline));
    }

    private ChatTimelineCache CreateCache(int maxEntries = ChatTimelineCache.DefaultMaxEntries) =>
        new(_source, _library, NullLogger<ChatTimelineCache>.Instance, maxEntries);

    private Task<ChatTimeline> GetAsync(
        ChatTimelineCache cache, string id, bool recording = false, double leadIn = LeadIn) =>
        cache.GetAsync(id, SessionDirectory(id), leadIn, recording, CancellationToken.None);

    private string SessionDirectory(string id)
    {
        string directory = Path.Combine(_temp.Path, id);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private string PartPath(int part, string id = "s1") =>
        Path.Combine(SessionDirectory(id), PartFiles.Playlist(part));

    private void WritePart(int part, DateTimeOffset pdt, double seconds, bool live = false) =>
        WritePart("s1", part, pdt, seconds, live);

    private void WritePart(string id, int part, DateTimeOffset pdt, double seconds, bool live = false)
    {
        string[][] segments = [Segment("seg.m4s", pdt.ToString("O"), seconds)];
        string text = live
            ? LivePlaylist(10, "init.mp4", segments)
            : Playlist(10, "init.mp4", segments);
        File.WriteAllText(PartPath(part, id), text);
    }

    private static RecordingSummary Summary(string id, bool recording) =>
        new(id, "channel", "t", "g", Start, null, recording, null, null, 1, 1, false, []);

    /// <summary>The stitched duration: the end of the last mapped media second.</summary>
    private static double Duration(ChatTimeline timeline) =>
        timeline.WallRanges(0, double.MaxValue).Sum(range => (range.To - range.From).TotalSeconds);

    private static void AssertSame(ChatTimeline expected, ChatTimeline actual)
    {
        Assert.Equal(expected.LeadInSeconds, actual.LeadInSeconds);
        Assert.Equal(expected.HasParts, actual.HasParts);
        Assert.Equal(expected.WallRanges(0, double.MaxValue), actual.WallRanges(0, double.MaxValue));
        Assert.Equal(expected.PartGaps(), actual.PartGaps());
        foreach (double offset in new[] { -10d, 0, 5, 12, 25, 31, 45, 60 })
        {
            long at = Start.AddSeconds(offset).ToUnixTimeMilliseconds();
            Assert.Equal(expected.MapToMedia(at), actual.MapToMedia(at));
            Assert.Equal(expected.MapGapEndToMedia(at), actual.MapGapEndToMedia(at));
        }
    }
}
