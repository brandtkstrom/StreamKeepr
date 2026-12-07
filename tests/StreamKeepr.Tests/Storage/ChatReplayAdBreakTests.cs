using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Configuration;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Storage;

/// <summary>
/// Documents how chat replay accounts for ad breaks via <see cref="RecordingTimeline"/>
/// (backend-UI contract §3b, #428): messages during a skipped ad break are omitted, messages
/// after it shift by the announced length to stay synchronized with post-ad media, and the ad
/// break surfaces as a zero-width media-point gap divider.
/// </summary>
public sealed class ChatReplayAdBreakTests : IDisposable
{
    private static readonly DateTimeOffset StartedAt =
        new(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "streamkeepr-tests", Guid.NewGuid().ToString("N"));

    public ChatReplayAdBreakTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Recording_timeline_omits_messages_during_an_ad_break_and_keeps_post_ad_messages_in_sync()
    {
        DateTimeOffset pdt = StartedAt.AddSeconds(12);
        RecordingTimeline timeline = RecordingTimeline.Create(
            StartedAt,
            leadInSeconds: 12,
            [new TimelinePart(1, pdt, 100)],
            [new AdBreak(1, pdt.AddSeconds(30), 60)]);

        // Before ad break: wall 10s -> media 10s.
        Assert.Equal(10, timeline.MapToMedia(StartedAt.AddSeconds(10).ToUnixTimeMilliseconds()));
        // Inside ad break (wall 30..90s): omitted.
        Assert.Null(timeline.MapToMedia(StartedAt.AddSeconds(50).ToUnixTimeMilliseconds()));
        // After ad break: wall 100s -> media 40s (30s pre-ad + 10s post-ad).
        Assert.Equal(40, timeline.MapToMedia(StartedAt.AddSeconds(100).ToUnixTimeMilliseconds()));
        // Reported as a zero-width media-point gap at 30s of length 60s.
        MediaGap gap = Assert.Single(timeline.MediaGaps);
        Assert.Equal(new MediaGap(MediaGapKind.AdBreak, 30, 30, 60), gap);
    }

    [Fact]
    public async Task Chat_reader_omits_in_ad_messages_shifts_post_ad_messages_and_emits_gap_divider()
    {
        var clock = new FakeTimeProvider(StartedAt);
        var records = new ChatTestRecords(_root);
        var options = new ChatOptions { LeadInSeconds = 12 };
        ChatLogStore store = records.CreateStore(options, clock);
        ChatReader reader = records.CreateReader(store, options);

        var summary = new RecordingSummary(
            "20261201T180000Z_1",
            "chan",
            "Title",
            "Game",
            StartedAt,
            StartedAt.AddSeconds(160),
            IsRecording: false,
            DurationSeconds: 100,
            SizeBytes: 1,
            PartCount: 1,
            SegmentCount: 1,
            HasThumbnail: false,
            Chapters: [],
            HasChat: true);
        records.AddSession(summary);

        DateTimeOffset pdt = StartedAt.AddSeconds(12);
        string directory = store.SessionDirectory(summary);
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(
            Path.Combine(directory, "p001.m3u8"),
            "#EXTM3U\n#EXT-X-TARGETDURATION:100\n" +
            $"#EXT-X-PROGRAM-DATE-TIME:{pdt:O}\n" +
            "#EXTINF:100.000000,\np001_00000.m4s\n");

        await AdBreaks.AppendAsync(
            records.Contexts, summary.Id, part: 1, pdt.AddSeconds(30), announcedSeconds: 60, CancellationToken.None);

        store.OpenSession(summary, ChatSources.Anonymous);
        Append(store, "m-before", StartedAt.AddSeconds(10), "before ad");
        Append(store, "m-during", StartedAt.AddSeconds(50), "during ad");
        Append(store, "m-after", StartedAt.AddSeconds(100), "after ad");
        store.CloseSession(summary.Id, finalize: true);

        ChatQueryResult result = await reader.QueryAsync(
            summary, fromSec: 0, toSec: 100, limit: 100, syncOffsetSec: 0, CancellationToken.None);

        Assert.Equal(["m-before", "m-after"], result.Messages.Select(m => m.Id));
        Assert.Equal(10, result.Messages[0].Mt);
        Assert.Equal(40, result.Messages[1].Mt);

        ChatQueryGap gap = Assert.Single(result.Gaps);
        Assert.Equal(new ChatQueryGap(30, 30, 60), gap);
    }

    private static void Append(ChatLogStore store, string id, DateTimeOffset at, string text) =>
        store.Append("chan", new ChatSourceEvent.MessageEvent(new ChatMessage(
            id, "chan", at.ToUnixTimeMilliseconds(), false, "42",
            "alice", "Alice", null, [], [], null, null, false, text)));
}
