using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using StreamKeepr.Hosting;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Hosting;

/// <summary>
/// The 301 from <c>docs/plans/watch-url.md</c>: a link that names the right recording with the wrong
/// channel is sent to the one address the streamer would share, and the query rides along.
/// </summary>
public sealed class WatchUrlRedirectTests
{
    private const string RecorderAt = "nightjar_tv";
    private const string StreamId = "431290118";

    [Fact]
    public async Task The_canonical_address_is_answered_rather_than_redirected()
    {
        Run result = await RunAsync(HttpMethods.Get, $"/r/{RecorderAt}/{StreamId}");

        Assert.True(result.NextCalled);
        Assert.Equal(StatusCodes.Status200OK, result.Context.Response.StatusCode);
        Assert.False(result.Context.Response.Headers.ContainsKey("Location"));
    }

    [Theory]
    // Another channel's link still names a recording this app knows.
    [InlineData("someone-else")]
    // A differently cased spelling is corrected to the spelling that is stored.
    [InlineData("NIGHTJAR_TV")]
    public async Task A_link_naming_another_channel_is_sent_to_the_canonical_address(string channel)
    {
        Run result = await RunAsync(HttpMethods.Get, $"/r/{channel}/{StreamId}");

        Assert.False(result.NextCalled);
        Assert.Equal(StatusCodes.Status301MovedPermanently, result.Context.Response.StatusCode);
        Assert.Equal($"/r/{RecorderAt}/{StreamId}", result.Context.Response.Headers.Location);
    }

    [Fact]
    public async Task The_query_survives_the_correction()
    {
        Run result = await RunAsync(HttpMethods.Get, $"/r/someone-else/{StreamId}?autoplay=1");

        Assert.Equal(
            $"/r/{RecorderAt}/{StreamId}?autoplay=1",
            result.Context.Response.Headers.Location);
    }

    [Fact]
    public async Task An_unknown_stream_id_is_left_to_the_page()
    {
        Run result = await RunAsync(HttpMethods.Get, "/r/someone-else/999999999");

        Assert.True(result.NextCalled);
        Assert.False(result.Context.Response.Headers.ContainsKey("Location"));
    }

    [Theory]
    // A browser rewrites a 301 into a GET, so answering one here would silently drop the request.
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task A_state_changing_request_is_never_turned_into_a_get(string method)
    {
        Run result = await RunAsync(method, $"/r/someone-else/{StreamId}");

        Assert.True(result.NextCalled);
        Assert.False(result.Context.Response.Headers.ContainsKey("Location"));
    }

    [Fact]
    public async Task The_older_address_is_sent_to_the_canonical_one()
    {
        Run result = await RunAsync(HttpMethods.Get, "/r/20261115T090000Z_1");

        Assert.False(result.NextCalled);
        Assert.Equal(StatusCodes.Status301MovedPermanently, result.Context.Response.StatusCode);
        Assert.Equal($"/r/{RecorderAt}/{StreamId}", result.Context.Response.Headers.Location);
    }

    [Fact]
    public async Task The_query_survives_the_correction_of_the_older_address()
    {
        Run result = await RunAsync(HttpMethods.Get, "/r/20261115T090000Z_1?autoplay=1");

        Assert.Equal(
            $"/r/{RecorderAt}/{StreamId}?autoplay=1",
            result.Context.Response.Headers.Location);
    }

    [Fact]
    public async Task An_unknown_record_id_is_left_to_the_page()
    {
        Run result = await RunAsync(HttpMethods.Get, "/r/no-such-record");

        Assert.True(result.NextCalled);
        Assert.False(result.Context.Response.Headers.ContainsKey("Location"));
    }

    [Fact]
    public async Task A_recording_without_a_stream_id_keeps_its_record_id_address()
    {
        // There is nothing to redirect to: the older address is the only one it has.
        Run result = await RunAsync(HttpMethods.Get, "/r/20261115T090000Z_1", Summary(streamId: ""));

        Assert.True(result.NextCalled);
        Assert.False(result.Context.Response.Headers.ContainsKey("Location"));
    }

    [Fact]
    public async Task A_stored_channel_spelled_differently_is_not_redirected_to_itself()
    {
        // The target is built from the stored login, so comparing the finished address is what stops
        // a mixed-case stored login from answering the normalized link with the same URL forever.
        Run result = await RunAsync(
            HttpMethods.Get,
            $"/r/{RecorderAt}/{StreamId}",
            Summary(channel: "NightJar_TV"));

        Assert.True(result.NextCalled);
        Assert.False(result.Context.Response.Headers.ContainsKey("Location"));
    }

    [Fact]
    public async Task A_recording_with_no_channel_keeps_its_record_id_address()
    {
        Run result = await RunAsync(
            HttpMethods.Get,
            "/r/20261115T090000Z_1",
            Summary(channel: ""));

        Assert.True(result.NextCalled);
        Assert.False(result.Context.Response.Headers.ContainsKey("Location"));
    }

    [Fact]
    public async Task The_middleware_is_wired_into_the_running_pipeline()
    {
        using StreamKeeprAppFactory factory = CreateFactory();
        // A redirect has to be observed, not followed: following it would show the destination's
        // success and hide whether this link was corrected at all.
        using HttpClient client = factory.CreateClient(
            new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // Recovery scans the recordings root at startup and owns the index until it has loaded, so
        // the seed has to wait for it or it is simply replaced by the scan's result.
        RecordingLibrary library = factory.Services.GetRequiredService<RecordingLibrary>();
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            await library.WhenLoadedAsync(timeout.Token);
        library.Upsert(Summary());
        Assert.NotNull(library.FindByStreamId(StreamId));

        using HttpResponseMessage response = await client.GetAsync($"/r/someone-else/{StreamId}");

        Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
        Assert.Equal($"/r/{RecorderAt}/{StreamId}", response.Headers.Location?.OriginalString);

        // The older record-id address is corrected by the same running pipeline, not only the
        // differently-cased-channel case: that is the link an already-shared URL uses.
        using HttpResponseMessage older = await client.GetAsync("/r/20261115T090000Z_1");

        Assert.Equal(HttpStatusCode.MovedPermanently, older.StatusCode);
        Assert.Equal($"/r/{RecorderAt}/{StreamId}", older.Headers.Location?.OriginalString);
    }

    private static StreamKeeprAppFactory CreateFactory() =>
        new(configureTestServices: services => services.WithoutRetryDelays());

    private static RecordingSummary Summary(string streamId = StreamId, string channel = RecorderAt) =>
        new(
            Id: "20261115T090000Z_1",
            Channel: channel,
            Title: "Night chef",
            Game: "Food",
            StartedAt: new DateTimeOffset(2026, 11, 15, 9, 0, 0, TimeSpan.Zero),
            EndedAt: new DateTimeOffset(2026, 11, 15, 10, 0, 0, TimeSpan.Zero),
            IsRecording: false,
            DurationSeconds: 3600,
            SizeBytes: 1024,
            PartCount: 1,
            SegmentCount: 8,
            HasThumbnail: false,
            Chapters: [],
            StreamId: streamId);

    private static async Task<Run> RunAsync(
        string method,
        string pathAndQuery,
        RecordingSummary? summary = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = pathAndQuery.Split('?')[0];
        context.Request.QueryString = new QueryString(
            pathAndQuery.Contains('?', StringComparison.Ordinal)
                ? pathAndQuery[pathAndQuery.IndexOf('?', StringComparison.Ordinal)..]
                : "");

        var library = new RecordingLibrary(TimeProvider.System, NullLogger<RecordingLibrary>.Instance);
        library.Upsert(summary ?? Summary());

        bool nextCalled = false;
        var middleware = new WatchUrlRedirect(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            library);

        await middleware.InvokeAsync(context);
        return new Run(context, nextCalled);
    }

    private sealed record Run(DefaultHttpContext Context, bool NextCalled);
}
