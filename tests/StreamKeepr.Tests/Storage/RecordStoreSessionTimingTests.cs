using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Infrastructure.Media;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Storage;

/// <summary>
/// The record-store adapter behind <see cref="ISessionTimingReader"/>: the stored chat lead-in
/// with the configured default as its fallback, and the session's ad breaks, in one read.
/// </summary>
public sealed class RecordStoreSessionTimingTests : IDisposable
{
    private const string Channel = "channel";
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();
    private readonly ChatTestRecords _records;
    private readonly ChatOptions _chatOptions = new() { LeadInSeconds = 12 };

    public RecordStoreSessionTimingTests() => _records = new ChatTestRecords(_temp.Path);

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Default_lead_in_is_the_configured_value() =>
        Assert.Equal(12, CreateReader().DefaultLeadInSeconds);

    [Fact]
    public async Task Falls_back_to_the_configured_default_without_a_chat_row()
    {
        RecordingSummary summary = Summary("20260101T120000Z_1");
        _records.AddSession(summary);

        SessionTiming timing = await CreateReader().ReadAsync(Scope(summary), CancellationToken.None);

        Assert.Equal(12, timing.LeadInSeconds);
        Assert.Empty(timing.AdBreaks);
    }

    [Fact]
    public async Task Reads_the_stored_lead_in_over_the_configured_default()
    {
        RecordingSummary summary = Summary("20260101T120000Z_2");
        _records.AddSession(summary);
        await _records.SetChatLeadInAsync(summary, 15);

        SessionTiming timing = await CreateReader().ReadAsync(Scope(summary), CancellationToken.None);

        Assert.Equal(15, timing.LeadInSeconds);
    }

    [Fact]
    public async Task Keeps_an_explicit_zero_lead_in()
    {
        RecordingSummary summary = Summary("20260101T120000Z_3");
        _records.AddSession(summary);
        await _records.SetChatLeadInAsync(summary, 0);

        SessionTiming timing = await CreateReader().ReadAsync(Scope(summary), CancellationToken.None);

        Assert.Equal(0, timing.LeadInSeconds);
    }

    [Fact]
    public async Task Returns_the_sessions_ad_breaks_in_play_order()
    {
        RecordingSummary summary = Summary("20260101T120000Z_4");
        _records.AddSession(summary);
        await AdBreaks.AppendRangeAsync(
            _records.Contexts,
            summary.Id,
            [
                new AdBreak(2, Start.AddSeconds(90), 30),
                new AdBreak(1, Start.AddSeconds(30), 60),
            ],
            CancellationToken.None);

        SessionTiming timing = await CreateReader().ReadAsync(Scope(summary), CancellationToken.None);

        Assert.Equal(
            [new AdBreak(1, Start.AddSeconds(30), 60), new AdBreak(2, Start.AddSeconds(90), 30)],
            timing.AdBreaks);
    }

    [Fact]
    public async Task Returns_no_ad_breaks_for_a_session_without_any()
    {
        RecordingSummary summary = Summary("20260101T120000Z_5");
        _records.AddSession(summary);

        SessionTiming timing = await CreateReader().ReadAsync(Scope(summary), CancellationToken.None);

        Assert.Empty(timing.AdBreaks);
    }

    [Fact]
    public async Task Returns_only_this_sessions_ad_breaks()
    {
        RecordingSummary mine = Summary("20260101T120000Z_6");
        RecordingSummary other = Summary("20260101T120000Z_7");
        _records.AddSession(mine);
        _records.AddSession(other);
        await AdBreaks.AppendRangeAsync(
            _records.Contexts,
            other.Id,
            [new AdBreak(1, Start.AddSeconds(30), 60)],
            CancellationToken.None);

        SessionTiming timing = await CreateReader().ReadAsync(Scope(mine), CancellationToken.None);

        Assert.Empty(timing.AdBreaks);
    }

    [Fact]
    public async Task The_stored_lead_in_and_ad_breaks_reach_a_timeline()
    {
        RecordingSummary summary = Summary("20260101T120000Z_8");
        _records.AddSession(summary);
        await _records.SetChatLeadInAsync(summary, 9);
        await AdBreaks.AppendRangeAsync(
            _records.Contexts,
            summary.Id,
            [new AdBreak(1, summary.StartedAt.AddSeconds(30), 60)],
            CancellationToken.None);
        Directory.CreateDirectory(Path.Combine(_temp.Path, Channel, summary.Id));
        File.WriteAllText(
            Path.Combine(_temp.Path, Channel, summary.Id, PartFiles.Playlist(1)),
            PlaylistTestData.Playlist(
                10,
                "init.mp4",
                [PlaylistTestData.Segment("seg.m4s", summary.StartedAt.ToString("O"), 100)]));
        using RecordingTimelineCache cache = _records.CreateTimelineCache(
            _chatOptions,
            timing: CreateReader());

        RecordingTimelineResult result = await cache.GetAsync(summary, CancellationToken.None);

        Assert.Equal(9, result.Timeline.LeadInSeconds);
        // The stored lead-in shifts the timeline's origin, so the break lands 21s into the media.
        Assert.Equal(
            new MediaGap(MediaGapKind.AdBreak, 21, 30, 60),
            Assert.Single(result.Timeline.MediaGaps));
    }

    private RecordStoreSessionTiming CreateReader() =>
        new(_records.Contexts, Options.Create(_chatOptions));

    private SessionScope Scope(RecordingSummary summary) =>
        SessionScope.TryCreate(_temp.Path, summary.Channel, summary.Id, out SessionScope? scope)
            ? scope
            : throw new InvalidOperationException("The test built an unsafe session id.");

    private static RecordingSummary Summary(string id) =>
        new(id, Channel, "t", "g", Start, null, false, null, null, 1, 1, false, []);
}
