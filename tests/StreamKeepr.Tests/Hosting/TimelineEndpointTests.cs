using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Hosting;

public sealed class TimelineEndpointTests
{
    private static readonly DateTimeOffset StartedAt =
        new(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Complete_multi_part_recording_returns_pieces_gaps_and_no_store_matching_viewers_wall_duration()
    {
        using StreamKeeprAppFactory factory = CreateFactory();
        RecordingSummary summary = Upsert(factory, Finished(
            durationSeconds: 12,
            endedAt: StartedAt.AddSeconds(32),
            partCount: 2));

        WritePart(factory, summary, part: 1, StartedAt.AddSeconds(12), segmentSeconds: 6);
        WritePart(factory, summary, part: 2, StartedAt.AddSeconds(38), segmentSeconds: 6);

        using HttpClient client = factory.CreateClient();
        using HttpResponseMessage response = await client.GetAsync($"/api/recordings/{summary.Id}/timeline");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());

        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement root = json.RootElement;
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal(summary.Id, root.GetProperty("recordingId").GetString());
        Assert.Equal("complete", root.GetProperty("state").GetString());
        Assert.Equal(12, root.GetProperty("mediaDurationSec").GetDouble());
        Assert.Equal(32, root.GetProperty("wallDurationSec").GetInt64());
        Assert.False(root.TryGetProperty("gaps", out _));

        JsonElement pieces = root.GetProperty("pieces");
        Assert.Equal(2, pieces.GetArrayLength());
        Assert.Equal(0, pieces[0].GetProperty("wallStart").GetDouble());
        Assert.Equal(0, pieces[0].GetProperty("mediaStart").GetDouble());
        Assert.Equal(6, pieces[0].GetProperty("seconds").GetDouble());
        Assert.Equal(26, pieces[1].GetProperty("wallStart").GetDouble());
        Assert.Equal(6, pieces[1].GetProperty("mediaStart").GetDouble());
        Assert.Equal(6, pieces[1].GetProperty("seconds").GetDouble());

        JsonElement gaps = root.GetProperty("mediaGaps");
        Assert.Equal(1, gaps.GetArrayLength());
        Assert.Equal("unrecorded", gaps[0].GetProperty("kind").GetString());
        Assert.Equal(6, gaps[0].GetProperty("wallStart").GetDouble());
        Assert.Equal(6, gaps[0].GetProperty("mediaAt").GetDouble());
        Assert.Equal(20, gaps[0].GetProperty("seconds").GetDouble());

        // wallDurationSec matches /viewers' durationSec.
        using HttpResponseMessage viewersResponse = await client.GetAsync($"/api/recordings/{summary.Id}/viewers");
        Assert.Equal(HttpStatusCode.OK, viewersResponse.StatusCode);
        using JsonDocument viewers = JsonDocument.Parse(await viewersResponse.Content.ReadAsStringAsync());
        Assert.Equal(
            viewers.RootElement.GetProperty("durationSec").GetInt64(),
            root.GetProperty("wallDurationSec").GetInt64());
    }

    [Fact]
    public async Task Lead_in_uses_chat_session_row_when_present_and_option_otherwise()
    {
        using StreamKeeprAppFactory factory = CreateFactory(
            new Dictionary<string, string?> { ["Chat:LeadInSeconds"] = "8" });
        RecordingSummary withoutChat = Upsert(factory, Finished(
            id: "20261201T180000Z_1", durationSeconds: 6, endedAt: StartedAt.AddSeconds(20)));
        RecordingSummary withChat = Upsert(factory, Finished(
            id: "20261201T180000Z_2", durationSeconds: 6, endedAt: StartedAt.AddSeconds(20)));

        WritePart(factory, withoutChat, part: 1, StartedAt.AddSeconds(20), segmentSeconds: 6);
        WritePart(factory, withChat, part: 1, StartedAt.AddSeconds(20), segmentSeconds: 6);
        await RecordChatLeadInAsync(factory, withChat, leadInSeconds: 15);

        using HttpClient client = factory.CreateClient();

        using JsonDocument optionDoc = await GetJsonAsync(client, withoutChat.Id);
        Assert.Equal(12, optionDoc.RootElement.GetProperty("pieces")[0].GetProperty("wallStart").GetDouble());

        using JsonDocument chatRowDoc = await GetJsonAsync(client, withChat.Id);
        Assert.Equal(5, chatRowDoc.RootElement.GetProperty("pieces")[0].GetProperty("wallStart").GetDouble());
    }

    [Fact]
    public async Task Recording_without_media_returns_empty_pieces_and_media_gaps()
    {
        using StreamKeeprAppFactory factory = CreateFactory();
        RecordingSummary summary = Upsert(factory, Finished(durationSeconds: 0, endedAt: StartedAt));
        using HttpClient client = factory.CreateClient();

        using JsonDocument json = await GetJsonAsync(client, summary.Id);

        Assert.Equal(0, json.RootElement.GetProperty("mediaDurationSec").GetDouble());
        Assert.Equal(0, json.RootElement.GetProperty("pieces").GetArrayLength());
        Assert.Equal(0, json.RootElement.GetProperty("mediaGaps").GetArrayLength());
    }

    [Fact]
    public async Task Live_recording_reports_recording_state_and_live_wall_duration()
    {
        var clock = new FakeTimeProvider(StartedAt.AddSeconds(95.4));
        using StreamKeeprAppFactory factory = CreateFactory(clock: clock);
        RecordingSummary summary = Upsert(factory, Finished(durationSeconds: 0) with
        {
            EndedAt = null,
            IsRecording = true,
            DurationSeconds = null,
        });
        WritePart(factory, summary, part: 1, StartedAt.AddSeconds(12), segmentSeconds: 6);
        using HttpClient client = factory.CreateClient();

        using JsonDocument json = await GetJsonAsync(client, summary.Id);

        Assert.Equal("recording", json.RootElement.GetProperty("state").GetString());
        Assert.Equal(6, json.RootElement.GetProperty("mediaDurationSec").GetDouble());
        Assert.Equal(95, json.RootElement.GetProperty("wallDurationSec").GetInt64());
        Assert.Equal(1, json.RootElement.GetProperty("pieces").GetArrayLength());
        Assert.Equal(0, json.RootElement.GetProperty("mediaGaps").GetArrayLength());
    }

    [Theory]
    [InlineData("20261201T180000Z_404")]
    [InlineData("missing")]
    public async Task Unknown_recordings_return_404_without_caching(string id)
    {
        using StreamKeeprAppFactory factory = CreateFactory();
        Upsert(factory, Finished(durationSeconds: 6));
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync($"/api/recordings/{id}/timeline");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Stored_ad_breaks_appear_as_ad_gaps_and_split_pieces_in_media_order()
    {
        using StreamKeeprAppFactory factory = CreateFactory();
        RecordingSummary summary = Upsert(factory, Finished(
            durationSeconds: 120,
            endedAt: StartedAt.AddSeconds(210),
            partCount: 2));

        DateTimeOffset part1Pdt = StartedAt.AddSeconds(12);
        WritePart(factory, summary, part: 1, part1Pdt, segmentSeconds: 60);
        WritePart(factory, summary, part: 2, part1Pdt.AddSeconds(150), segmentSeconds: 60);
        await RecordAdBreakAsync(factory, summary, part: 1, part1Pdt.AddSeconds(25), announcedSeconds: 30);

        using HttpClient client = factory.CreateClient();
        using JsonDocument json = await GetJsonAsync(client, summary.Id);
        JsonElement root = json.RootElement;

        JsonElement pieces = root.GetProperty("pieces");
        Assert.Equal(3, pieces.GetArrayLength());
        Assert.Equal(0, pieces[0].GetProperty("wallStart").GetDouble());
        Assert.Equal(25, pieces[0].GetProperty("seconds").GetDouble());
        Assert.Equal(55, pieces[1].GetProperty("wallStart").GetDouble());
        Assert.Equal(25, pieces[1].GetProperty("mediaStart").GetDouble());
        Assert.Equal(35, pieces[1].GetProperty("seconds").GetDouble());
        Assert.Equal(150, pieces[2].GetProperty("wallStart").GetDouble());
        Assert.Equal(60, pieces[2].GetProperty("mediaStart").GetDouble());

        JsonElement gaps = root.GetProperty("mediaGaps");
        Assert.Equal(2, gaps.GetArrayLength());
        Assert.Equal("ad", gaps[0].GetProperty("kind").GetString());
        Assert.Equal(25, gaps[0].GetProperty("wallStart").GetDouble());
        Assert.Equal(25, gaps[0].GetProperty("mediaAt").GetDouble());
        Assert.Equal(30, gaps[0].GetProperty("seconds").GetDouble());
        Assert.Equal("unrecorded", gaps[1].GetProperty("kind").GetString());
        Assert.Equal(90, gaps[1].GetProperty("wallStart").GetDouble());
        Assert.Equal(60, gaps[1].GetProperty("mediaAt").GetDouble());
        Assert.Equal(60, gaps[1].GetProperty("seconds").GetDouble());
    }

    [Fact]
    public async Task Unsafe_channel_returns_empty_timeline_instead_of_failing()
    {
        using StreamKeeprAppFactory factory = CreateFactory();
        RecordingSummary summary = Upsert(factory, Finished(durationSeconds: 0, endedAt: StartedAt) with
        {
            Channel = "../evil",
        });
        using HttpClient client = factory.CreateClient();

        using JsonDocument json = await GetJsonAsync(client, summary.Id);

        Assert.Equal(0, json.RootElement.GetProperty("mediaDurationSec").GetDouble());
        Assert.Equal(0, json.RootElement.GetProperty("pieces").GetArrayLength());
        Assert.Equal(0, json.RootElement.GetProperty("mediaGaps").GetArrayLength());
    }

    private static StreamKeeprAppFactory CreateFactory(
        IReadOnlyDictionary<string, string?>? overrides = null,
        TimeProvider? clock = null) =>
        new(
            overrides: overrides,
            configureTestServices: services =>
            {
                if (clock is not null)
                    services.AddSingleton(clock);
            });

    private static RecordingSummary Finished(
        double durationSeconds,
        DateTimeOffset? endedAt = null,
        string id = "20261201T180000Z_1",
        int partCount = 1) => new(
            id,
            "chan",
            "Title",
            "Game",
            StartedAt,
            endedAt ?? StartedAt.AddSeconds(durationSeconds),
            IsRecording: false,
            DurationSeconds: durationSeconds,
            SizeBytes: 1,
            PartCount: partCount,
            SegmentCount: partCount,
            HasThumbnail: false,
            Chapters: []);

    private static RecordingSummary Upsert(StreamKeeprAppFactory factory, RecordingSummary summary)
    {
        factory.Services.GetRequiredService<RecordingLibrary>().Upsert(summary);
        return summary;
    }

    private static void WritePart(
        StreamKeeprAppFactory factory,
        RecordingSummary summary,
        int part,
        DateTimeOffset pdt,
        double segmentSeconds)
    {
        string directory = Path.Combine(factory.RecordingsRoot, summary.Channel, summary.Id);
        Directory.CreateDirectory(directory);
        string playlist =
            "#EXTM3U\n" +
            "#EXT-X-VERSION:7\n" +
            "#EXT-X-TARGETDURATION:6\n" +
            "#EXT-X-MEDIA-SEQUENCE:0\n" +
            $"#EXT-X-MAP:URI=\"init_{part:D3}.mp4\"\n" +
            $"#EXT-X-PROGRAM-DATE-TIME:{pdt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)}\n" +
            $"#EXTINF:{segmentSeconds.ToString("0.0", CultureInfo.InvariantCulture)},\n" +
            $"p{part:D3}_00000.m4s\n";
        File.WriteAllText(Path.Combine(directory, $"p{part:D3}.m3u8"), playlist);
    }

    private static async Task RecordChatLeadInAsync(
        StreamKeeprAppFactory factory, RecordingSummary summary, int leadInSeconds)
    {
        IDbContextFactory<RecordStoreDbContext> records =
            factory.Services.GetRequiredService<IDbContextFactory<RecordStoreDbContext>>();
        await using RecordStoreDbContext db = await records.CreateDbContextAsync();
        db.Sessions.Add(new SessionRow
        {
            Id = summary.Id,
            Channel = summary.Channel,
            StreamId = summary.Id.Split('_')[1],
            StartedAt = summary.StartedAt,
            Status = SessionStatus.Complete,
        });
        db.ChatSessions.Add(new ChatSessionRow
        {
            SessionId = summary.Id,
            Source = ChatSources.Anonymous,
            Transport = "ws",
            Status = ChatStates.Complete,
            StartedAt = summary.StartedAt,
            LeadInSeconds = leadInSeconds,
        });
        await db.SaveChangesAsync();
    }

    private static async Task RecordAdBreakAsync(
        StreamKeeprAppFactory factory,
        RecordingSummary summary,
        int part,
        DateTimeOffset detectedAt,
        int announcedSeconds)
    {
        IDbContextFactory<RecordStoreDbContext> records =
            factory.Services.GetRequiredService<IDbContextFactory<RecordStoreDbContext>>();
        await using (RecordStoreDbContext db = await records.CreateDbContextAsync())
        {
            db.Sessions.Add(new SessionRow
            {
                Id = summary.Id,
                Channel = summary.Channel,
                StreamId = summary.Id.Split('_')[1],
                StartedAt = summary.StartedAt,
                Status = SessionStatus.Complete,
            });
            await db.SaveChangesAsync();
        }

        await AdBreaks.AppendAsync(records, summary.Id, part, detectedAt, announcedSeconds, CancellationToken.None);
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string id)
    {
        using HttpResponseMessage response = await client.GetAsync($"/api/recordings/{id}/timeline");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
}
