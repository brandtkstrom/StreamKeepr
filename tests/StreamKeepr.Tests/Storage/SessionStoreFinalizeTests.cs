using Microsoft.Extensions.Logging;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Tests.Hosting;

namespace StreamKeepr.Tests.Storage;

public sealed class SessionStoreFinalizeTests
{
    [Fact]
    public async Task Finalize_stitches_parts_in_numeric_order_with_one_endlist()
    {
        using var context = new SessionStoreTestContext();
        context.WritePart(
            2,
            PlaylistTestData.Segment("p002_00001.m4s", "2026-11-10T16:35:03Z", 2.5));
        context.WritePart(
            1,
            PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 1.5));
        context.WriteSegment(1, 1, 10);
        context.WriteSegment(2, 1, 20);

        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);
        context.Clock.Advance(TimeSpan.FromMinutes(2));
        await context.Store.FinalizeAsync(context.Session, CancellationToken.None);

        string index = await File.ReadAllTextAsync(context.IndexPath);
        Assert.StartsWith("#EXTM3U\n", index, StringComparison.Ordinal);
        Assert.Contains("#EXT-X-TARGETDURATION:12", index, StringComparison.Ordinal);
        Assert.Contains("#EXT-X-MAP:URI=\"init_001.mp4\"", index, StringComparison.Ordinal);
        Assert.Contains("#EXT-X-MAP:URI=\"init_002.mp4\"", index, StringComparison.Ordinal);
        Assert.Equal(1, SessionStoreTestContext.Occurrences(index, "#EXT-X-DISCONTINUITY"));
        Assert.Equal(1, SessionStoreTestContext.Occurrences(index, "#EXT-X-ENDLIST"));
        Assert.EndsWith("#EXT-X-ENDLIST\n", index, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', index);
        Assert.True(
            index.IndexOf("p001_00001.m4s", StringComparison.Ordinal)
            < index.IndexOf("p002_00001.m4s", StringComparison.Ordinal));

        var manifest = await context.Store.TryLoadAsync(context.Scope, CancellationToken.None);
        Assert.NotNull(manifest);
        Assert.Equal(SessionStatus.Complete, manifest.Status);
        Assert.Equal(SessionStoreTestContext.Now.AddMinutes(2), manifest.EndedAt);
        Assert.Equal(4.0, manifest.DurationSeconds);
        Assert.Equal(3 + 3 + 10 + 20 + new FileInfo(context.IndexPath).Length, manifest.SizeBytes);
        Assert.Equal(2, manifest.PartCount);
        Assert.Equal(2, manifest.SegmentCount);

        RecordingSummary summary = Assert.IsType<RecordingSummary>(
            context.Library.Find(context.Session.Id));
        Assert.False(summary.IsRecording);
        Assert.Equal(2, summary.PartCount);
        Assert.Equal(2, summary.SegmentCount);
        Assert.Equal(manifest.EndedAt, summary.EndedAt);
        Assert.Equal(manifest.DurationSeconds, summary.DurationSeconds);
        Assert.Equal(manifest.SizeBytes, summary.SizeBytes);

        Assert.False(File.Exists(Path.Combine(context.Directory, "session.json")));
        Assert.False(File.Exists(context.IndexPath + ".tmp"));
    }

    [Fact]
    public async Task Finalize_deletes_a_session_that_never_produced_media()
    {
        using var context = new SessionStoreTestContext();
        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);

        // A header-only part playlist has no segment URI and does not count as media.
        await File.WriteAllTextAsync(
            context.PartPath(1), "#EXTM3U\n#EXT-X-TARGETDURATION:6\n", CancellationToken.None);

        await context.Store.FinalizeAsync(context.Session, CancellationToken.None);

        Assert.False(Directory.Exists(context.Directory));
        Assert.Null(await context.Store.TryLoadAsync(context.Scope, CancellationToken.None));
        Assert.Null(await context.Store.SummarizeAsync(context.Scope, CancellationToken.None));
    }

    [Fact]
    public async Task Finalize_deletes_a_session_whose_only_segment_line_is_unterminated()
    {
        using var context = new SessionStoreTestContext();
        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);

        // A segment line without its line feed is still being written; the part playlist has
        // no complete segment line, so it is not media and the session has none.
        await File.WriteAllTextAsync(
            context.PartPath(1),
            "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\np001_00000.m4s",
            CancellationToken.None);

        await context.Store.FinalizeAsync(context.Session, CancellationToken.None);

        Assert.False(Directory.Exists(context.Directory));
        Assert.Null(context.Library.Find(context.Session.Id));
    }

    [Fact]
    public async Task AppendMetadata_records_changes_and_skips_repeated_observations()
    {
        using var context = new SessionStoreTestContext();
        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);

        await context.Store.AppendMetadataAsync(
            context.Session, context.Metadata(), CancellationToken.None);

        var unchanged = await context.Store.TryLoadAsync(context.Scope, CancellationToken.None);
        Assert.NotNull(unchanged);
        Assert.Single(unchanged.Metadata);

        context.Clock.Advance(TimeSpan.FromMinutes(1));
        await context.Store.AppendMetadataAsync(
            context.Session, context.Metadata("Title two", "Game two"), CancellationToken.None);
        await context.Store.AppendMetadataAsync(
            context.Session, context.Metadata("Title two", "Game two"), CancellationToken.None);
        await context.Store.AppendMetadataAsync(
            context.Session, context.Metadata("Title two", "Game three"), CancellationToken.None);

        var manifest = await context.Store.TryLoadAsync(context.Scope, CancellationToken.None);
        Assert.NotNull(manifest);
        Assert.Collection(
            manifest.Metadata,
            first => Assert.Equal("A stream", first.Title),
            second =>
            {
                Assert.Equal("Title two", second.Title);
                Assert.Equal("Game two", second.Game);
                Assert.Equal(SessionStoreTestContext.Now.AddMinutes(1), second.At);
            },
            third =>
            {
                Assert.Equal("Title two", third.Title);
                Assert.Equal("Game three", third.Game);
            });
    }

    [Fact]
    public async Task Finalize_preserves_the_original_end_time_when_refinalized()
    {
        using var context = new SessionStoreTestContext();
        context.WritePart(
            1,
            PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 6));
        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);

        context.Clock.Advance(TimeSpan.FromMinutes(1));
        await context.Store.FinalizeAsync(context.Session, CancellationToken.None);
        var first = await context.Store.TryLoadAsync(context.Scope, CancellationToken.None);

        context.Clock.Advance(TimeSpan.FromMinutes(10));
        await context.Store.FinalizeAsync(context.Session, CancellationToken.None);
        var second = await context.Store.TryLoadAsync(context.Scope, CancellationToken.None);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(first.EndedAt, second.EndedAt);
        Assert.Equal(SessionStatus.Complete, second.Status);
        Assert.Equal(
            1,
            SessionStoreTestContext.Occurrences(
                await File.ReadAllTextAsync(context.IndexPath), "#EXT-X-ENDLIST"));
    }

    [Fact]
    public async Task A_failed_index_write_leaves_the_previous_index_and_manifest()
    {
        using var context = new SessionStoreTestContext();
        context.WritePart(
            1,
            PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 6));
        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);
        await context.Store.FinalizeAsync(context.Session, CancellationToken.None);
        string previous = await File.ReadAllTextAsync(context.IndexPath);

        context.WritePart(
            2,
            PlaylistTestData.Segment("p002_00001.m4s", "2026-11-10T16:35:06Z", 6));
        Directory.CreateDirectory(context.IndexPath + ".tmp");

        await Assert.ThrowsAnyAsync<Exception>(() =>
            context.Store.FinalizeAsync(context.Session, CancellationToken.None));

        Assert.Equal(previous, await File.ReadAllTextAsync(context.IndexPath));
        var manifest = await context.Store.TryLoadAsync(context.Scope, CancellationToken.None);
        Assert.NotNull(manifest);
        Assert.Equal(SessionStatus.Complete, manifest.Status);
    }

    [Fact]
    public async Task Finalize_ignores_a_part_playlist_outside_the_1_to_999_range()
    {
        using var context = new SessionStoreTestContext();
        context.WritePart(
            1,
            PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 6));
        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);

        await File.WriteAllTextAsync(
            context.PartPath(1000),
            PlaylistTestData.Playlist(
                6,
                "init_1000.mp4",
                PlaylistTestData.Segment("p1000_00001.m4s", "2026-11-10T16:35:06Z", 6)),
            CancellationToken.None);

        await context.Store.FinalizeAsync(context.Session, CancellationToken.None);

        string index = await File.ReadAllTextAsync(context.IndexPath);
        Assert.Contains("p001_00001.m4s", index, StringComparison.Ordinal);
        Assert.DoesNotContain("p1000_00001.m4s", index, StringComparison.Ordinal);
        Assert.Equal(1, SessionStoreTestContext.Occurrences(index, "#EXT-X-ENDLIST"));

        var manifest = await context.Store.TryLoadAsync(context.Scope, CancellationToken.None);
        Assert.NotNull(manifest);
        Assert.Equal(SessionStatus.Complete, manifest.Status);
    }

    [Fact]
    public async Task Finalize_logs_one_summary_with_elapsed_time_size_and_part_count()
    {
        using var logs = new ListLoggerProvider();
        using var loggers = TestLogging.Factory(logs);
        using var context = new SessionStoreTestContext(loggers: loggers);
        context.WritePart(
            1,
            PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 1.5));
        context.WritePart(
            2,
            PlaylistTestData.Segment("p002_00001.m4s", "2026-11-10T16:35:03Z", 2.5));
        context.WriteSegment(1, 1, 10);
        context.WriteSegment(2, 1, 20);

        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);

        // A header-only part has no media and is not stitched, so it is not counted.
        await File.WriteAllTextAsync(
            context.PartPath(3), "#EXTM3U\n#EXT-X-TARGETDURATION:6\n", CancellationToken.None);

        await context.Store.FinalizeAsync(context.Session, CancellationToken.None);

        var manifest = await context.Store.TryLoadAsync(context.Scope, CancellationToken.None);
        CapturedLogEntry summary = Assert.Single(
            logs.Entries, entry => entry.Message.StartsWith("Finalized session", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, summary.Level);
        Assert.Equal(context.Session.Id, summary.Properties["SessionId"]);
        Assert.Equal("streamer", summary.Properties["Channel"]);
        Assert.Equal(2, summary.Properties["PartCount"]);
        Assert.Equal(manifest!.SizeBytes, summary.Properties["SizeBytes"]);
        Assert.Equal(0.0, summary.Properties["ElapsedMs"]);
        Assert.Equal(
            ["Channel", "Directory", "ElapsedMs", "PartCount", "SessionId", "SizeBytes"],
            summary.Properties.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Finalize_refuses_a_part_that_is_not_whole()
    {
        using var context = new SessionStoreTestContext();
        context.WritePart(
            1,
            PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 1.5));
        context.WriteSegment(1, 1, 10);

        // A part whose last line is unterminated is a write in progress. Finalizing over it would
        // publish an index that skips whatever the unfinished tail still holds.
        string writing = PlaylistTestData.LivePlaylist(
            6,
            "init_002.mp4",
            PlaylistTestData.Segment("p002_00001.m4s", "2026-11-10T16:35:03Z", 2.5));
        await File.WriteAllTextAsync(context.PartPath(2), writing[..^1], CancellationToken.None);

        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => context.Store.FinalizeAsync(context.Session, CancellationToken.None));

        Assert.False(File.Exists(context.IndexPath));
        var manifest = await context.Store.TryLoadAsync(context.Scope, CancellationToken.None);
        Assert.Equal(SessionStatus.Recording, manifest!.Status);
    }

    [Fact]
    public async Task Finalize_stitches_the_audio_only_rendition_and_counts_it_in_the_size()
    {
        using var context = new SessionStoreTestContext();
        WriteTwoPartsWithAudio(context);

        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);
        await context.Store.FinalizeAsync(context.Session, CancellationToken.None);

        string audio = await File.ReadAllTextAsync(context.AudioIndexPath);
        Assert.Contains("#EXT-X-MAP:URI=\"init_001.mp4\"", audio, StringComparison.Ordinal);
        Assert.Contains("#EXT-X-MAP:URI=\"init_002.mp4\"", audio, StringComparison.Ordinal);
        Assert.Equal(1, SessionStoreTestContext.Occurrences(audio, "#EXT-X-DISCONTINUITY"));
        Assert.EndsWith("#EXT-X-ENDLIST\n", audio, StringComparison.Ordinal);
        Assert.True(
            audio.IndexOf("p001_00001.m4s", StringComparison.Ordinal)
            < audio.IndexOf("p002_00001.m4s", StringComparison.Ordinal));
        Assert.False(File.Exists(context.AudioIndexPath + ".tmp"));

        // Media: two 3-byte inits, 10 + 20 bytes of segments and the index. Audio-only: two
        // 2-byte inits, 4 + 4 bytes of segments and its index.
        var manifest = await context.Store.TryLoadAsync(context.Scope, CancellationToken.None);
        long media = 3 + 3 + 10 + 20 + new FileInfo(context.IndexPath).Length;
        long rendition = 2 + 2 + 4 + 4 + new FileInfo(context.AudioIndexPath).Length;
        Assert.Equal(media + rendition, manifest!.SizeBytes);
    }

    [Fact]
    public async Task Finalize_writes_no_audio_only_index_when_a_media_part_lacks_its_rendition()
    {
        using var context = new SessionStoreTestContext();
        WriteTwoPartsWithAudio(context);
        File.Delete(context.AudioPartPath(2));

        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);
        await context.Store.FinalizeAsync(context.Session, CancellationToken.None);

        Assert.True(File.Exists(context.IndexPath));
        Assert.False(File.Exists(context.AudioIndexPath));
    }

    [Fact]
    public async Task Finalize_writes_no_audio_only_index_when_a_rendition_part_is_not_whole()
    {
        using var context = new SessionStoreTestContext();
        WriteTwoPartsWithAudio(context);

        // The audio-only output stopped mid-write; the media is unaffected and still publishes.
        string audio = await File.ReadAllTextAsync(context.AudioPartPath(2));
        await File.WriteAllTextAsync(context.AudioPartPath(2), audio[..^1]);

        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);
        await context.Store.FinalizeAsync(context.Session, CancellationToken.None);

        Assert.True(File.Exists(context.IndexPath));
        Assert.False(File.Exists(context.AudioIndexPath));
        var manifest = await context.Store.TryLoadAsync(context.Scope, CancellationToken.None);
        Assert.Equal(SessionStatus.Complete, manifest!.Status);
    }

    [Fact]
    public async Task Reopen_removes_the_audio_only_index_with_the_session_index()
    {
        using var context = new SessionStoreTestContext();
        WriteTwoPartsWithAudio(context);
        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);
        await context.Store.FinalizeAsync(context.Session, CancellationToken.None);
        Assert.True(File.Exists(context.AudioIndexPath));

        await context.Store.ReopenAsync(context.Session, CancellationToken.None);

        Assert.False(File.Exists(context.IndexPath));
        Assert.False(File.Exists(context.AudioIndexPath));
    }

    private static void WriteTwoPartsWithAudio(SessionStoreTestContext context)
    {
        string[] first = PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 1.5);
        string[] second = PlaylistTestData.Segment("p002_00001.m4s", "2026-11-10T16:35:03Z", 2.5);
        context.WritePart(1, first);
        context.WritePart(2, second);
        context.WriteSegment(1, 1, 10);
        context.WriteSegment(2, 1, 20);
        context.WriteAudioPart(1, first);
        context.WriteAudioPart(2, second);
        context.WriteAudioSegment(1, 1);
        context.WriteAudioSegment(2, 1);
    }
}
