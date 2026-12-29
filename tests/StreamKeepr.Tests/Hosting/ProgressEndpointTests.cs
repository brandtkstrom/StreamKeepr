using StreamKeepr.Tests.Twitch;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Hosting;

public sealed class ProgressEndpointTests
{
    private static readonly DateTimeOffset StartedAt = new(2026, 11, 10, 16, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_valid_position_is_stored_and_returns_no_content()
    {
        using var factory = new StreamKeeprAppFactory();
        using HttpClient client = factory.CreateClient();
        Seed(factory, "r1");

        using HttpResponseMessage response = await PutAsync(client, "r1", """{"positionSec":125.5,"viewer":"signed-out"}""");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal(125.5, factory.Services.GetRequiredService<IViewingStore>().ResumePosition(Viewer.SignedOut, "r1"));
    }

    [Fact]
    public async Task A_valid_position_is_written_through_to_the_record_store()
    {
        using var factory = new StreamKeeprAppFactory();
        using HttpClient client = factory.CreateClient();
        Seed(factory, "r1");
        IDbContextFactory<RecordStoreDbContext> records =
            factory.Services.GetRequiredService<IDbContextFactory<RecordStoreDbContext>>();
        await using (RecordStoreDbContext db = await records.CreateDbContextAsync())
        {
            db.Sessions.Add(new SessionRow
            {
                Id = "r1",
                Channel = "ann",
                StreamId = "1",
                StartedAt = StartedAt,
                Status = SessionStatus.Complete,
            });
            await db.SaveChangesAsync();
        }

        using HttpResponseMessage response = await PutAsync(client, "r1", """{"positionSec":125.5,"viewer":"signed-out"}""");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await using RecordStoreDbContext check = await records.CreateDbContextAsync();
        ResumePositionRow row = await check.ResumePositions.SingleAsync();
        Assert.Equal(("r1", 125.5), (row.SessionId, row.PositionSeconds));
    }

    [Theory]
    [InlineData("""{"positionSec":-1,"viewer":"signed-out"}""")]
    [InlineData("""{"positionSec":"NaN","viewer":"signed-out"}""")]
    [InlineData("""{"positionSec":1e400,"viewer":"signed-out"}""")]
    [InlineData("""{"positionSec":5}""")]
    [InlineData("""{"positionSec":5,"viewer":null}""")]
    [InlineData("""{}""")]
    [InlineData("""not json""")]
    public async Task Invalid_positions_are_rejected(string body)
    {
        using var factory = new StreamKeeprAppFactory();
        using HttpClient client = factory.CreateClient();
        Seed(factory, "r1");

        using HttpResponseMessage response = await PutAsync(client, "r1", body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Null(factory.Services.GetRequiredService<IViewingStore>().ResumePosition(Viewer.SignedOut, "r1"));
    }

    [Fact]
    public async Task An_unknown_recording_is_not_found()
    {
        using var factory = new StreamKeeprAppFactory();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await PutAsync(client, "nope", """{"positionSec":5,"viewer":"signed-out"}""");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task A_page_opened_as_somebody_else_writes_nothing_for_anyone()
    {
        using var factory = new StreamKeeprAppFactory();
        using HttpClient client = factory.CreateClient();
        Seed(factory, "r1");

        // The page was opened signed in; the request is not (signed out in another tab).
        using HttpResponseMessage response = await PutAsync(
            client, "r1", """{"positionSec":125.5,"viewer":"123456"}""");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        IViewingStore viewing = factory.Services.GetRequiredService<IViewingStore>();
        Assert.Null(viewing.ResumePosition(Viewer.SignedOut, "r1"));
        Assert.Null(viewing.ResumePosition(Viewer.Person("123456"), "r1"));
    }

    [Theory]
    [InlineData("123456", HttpStatusCode.NoContent)]
    [InlineData("signed-out", HttpStatusCode.Conflict)]
    [InlineData("999", HttpStatusCode.Conflict)]
    public async Task A_signed_in_flush_is_saved_only_for_the_person_who_is_signed_in(
        string openedAs, HttpStatusCode expected)
    {
        using var harness = new AdminAuthHarness();
        Seed(harness.Factory, "r1");
        string cookie = (await harness.SignInAsync()).AuthCookie!.Split(';')[0];
        using HttpClient client = harness.CreateRequestClient();
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/recordings/r1/progress")
        {
            Content = new StringContent(
                $$"""{"positionSec":125.5,"viewer":"{{openedAs}}"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Cookie", cookie);

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
        IViewingStore viewing = harness.Factory.Services.GetRequiredService<IViewingStore>();
        Assert.Equal(
            expected == HttpStatusCode.NoContent ? 125.5 : null,
            viewing.ResumePosition(Viewer.Person("123456"), "r1"));
        Assert.Null(viewing.ResumePosition(Viewer.SignedOut, "r1"));
        Assert.Null(viewing.ResumePosition(Viewer.Person("999"), "r1"));
    }

    private static void Seed(StreamKeeprAppFactory factory, string id) =>
        factory.Services.GetRequiredService<RecordingLibrary>().Upsert(new RecordingSummary(
            id, "ann", "Title", "Game", StartedAt, StartedAt.AddHours(1), IsRecording: false,
            DurationSeconds: 3600, SizeBytes: 1, PartCount: 1, SegmentCount: 1,
            HasThumbnail: false, Chapters: []));

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, string id, string json) =>
        client.PutAsync(
            $"/api/recordings/{id}/progress",
            new StringContent(json, Encoding.UTF8, "application/json"));
}
