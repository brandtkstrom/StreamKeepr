using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Configuration;
using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Runtime;
using StreamKeepr.Infrastructure.Telemetry;
using StreamKeepr.Infrastructure.Twitch;
using StreamKeepr.Tests.Hosting;
using StreamKeepr.Tests.Runtime;
using StreamKeepr.Tests.Telemetry;

namespace StreamKeepr.Tests.Twitch;

public sealed class HelixPollerTests : IDisposable
{
    private readonly TestTelemetry _telemetry = new();

    public void Dispose() => _telemetry.Dispose();

    [Fact]
    public async Task A_poll_round_emits_one_span_with_bounded_attributes()
    {
        var pollStopped = new TaskCompletionSource<Activity>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == StreamKeeprTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "streamkeepr.twitch.poll")
                    pollStopped.TrySetResult(activity);
            },
        };
        ActivitySource.AddActivityListener(listener);

        var handler = new StubHandler(request => Task.FromResult(
            request.RequestUri!.Host == "id.twitch.tv" ? Token() : Streams("""{"data":[]}""")));
        var clock = new FakeTimeProvider(
            new DateTimeOffset(2026, 11, 10, 16, 30, 0, TimeSpan.Zero));
        var schedule = new PollSchedule(clock);
        TwitchStreamPoller poller = CreatePoller(handler, clock, schedule);
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var ambient = new Activity("ambient").Start();
        using var stop = new CancellationTokenSource();
        Task run = poller.RunAsync(
            () => ["streamer"],
            (_, _, _) =>
            {
                polled.TrySetResult();
                return ValueTask.CompletedTask;
            },
            stop.Token);

        await polled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Activity span = await pollStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("streamkeepr.twitch.poll", span.OperationName);
        Assert.Equal(default, span.ParentSpanId);
        Assert.Equal(ActivityKind.Internal, span.Kind);
        Assert.Equal(1, span.GetTagItem("channels.count"));
        Assert.Equal(1, span.GetTagItem("poll.batch_count"));
        Assert.Equal("ok", span.GetTagItem("poll.outcome"));
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
        Assert.DoesNotContain(
            span.Tags,
            tag => tag.Key.Contains("login", StringComparison.OrdinalIgnoreCase)
                || tag.Value?.ToString()?.Contains("streamer", StringComparison.Ordinal) == true);

        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_failed_poll_round_marks_its_span_as_an_error()
    {
        var pollStopped = new TaskCompletionSource<Activity>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == StreamKeeprTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "streamkeepr.twitch.poll")
                    pollStopped.TrySetResult(activity);
            },
        };
        ActivitySource.AddActivityListener(listener);

        var handler = new StubHandler(request => Task.FromResult(
            request.RequestUri!.Host == "id.twitch.tv"
                ? Token()
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var clock = new FakeTimeProvider(
            new DateTimeOffset(2026, 11, 10, 16, 30, 0, TimeSpan.Zero));
        TwitchStreamPoller poller = CreatePoller(handler, clock, new PollSchedule(clock));

        using var stop = new CancellationTokenSource();
        Task run = poller.RunAsync(
            () => ["streamer"], (_, _, _) => ValueTask.CompletedTask, stop.Token);

        Activity span = await pollStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("failed", span.GetTagItem("poll.outcome"));
        Assert.Equal(ActivityStatusCode.Error, span.Status);

        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Observe_maps_live_and_offline_channels()
    {
        var handler = new StubHandler(request => Task.FromResult(
            request.RequestUri!.Host == "id.twitch.tv"
                ? Token()
                : Streams("""
                    {"data":[
                      {"id":"123","user_login":"live","type":"live","title":"Title",
                       "game_name":"Game","started_at":"2026-11-10T16:30:00Z",
                       "thumbnail_url":"https://thumb/{width}x{height}"}
                    ]}
                    """)));
        TwitchStreamPoller poller = CreatePoller(handler);

        IReadOnlyDictionary<string, StreamObservation> observations =
            await poller.ObserveAsync(["live", "offline"], CancellationToken.None);

        var live = Assert.IsType<StreamObservation.Live>(observations["live"]);
        Assert.Equal("123", live.Stream.StreamId);
        Assert.Equal("Title", live.Stream.Title);
        Assert.Equal("Game", live.Stream.Game);
        Assert.Equal(
            new DateTimeOffset(2026, 11, 10, 16, 30, 0, TimeSpan.Zero),
            live.Stream.StartedAt);
        Assert.Equal("https://thumb/{width}x{height}", live.Stream.ThumbnailUrl);
        Assert.IsType<StreamObservation.Offline>(observations["offline"]);
    }

    [Fact]
    public async Task Observe_reads_the_helix_viewer_count_and_leaves_it_null_when_absent()
    {
        var handler = new StubHandler(request => Task.FromResult(
            request.RequestUri!.Host == "id.twitch.tv"
                ? Token()
                : Streams("""
                    {"data":[
                      {"id":"123","user_login":"counted","type":"live","title":"Title",
                       "game_name":"Game","started_at":"2026-11-10T16:30:00Z",
                       "viewer_count":1658},
                      {"id":"456","user_login":"uncounted","type":"live","title":"Title",
                       "game_name":"Game","started_at":"2026-11-10T16:30:00Z"}
                    ]}
                    """)));
        TwitchStreamPoller poller = CreatePoller(handler);

        IReadOnlyDictionary<string, StreamObservation> observations =
            await poller.ObserveAsync(["counted", "uncounted"], CancellationToken.None);

        Assert.Equal(1658, Assert.IsType<StreamObservation.Live>(observations["counted"]).Stream.ViewerCount);
        Assert.Null(Assert.IsType<StreamObservation.Live>(observations["uncounted"]).Stream.ViewerCount);
    }

    [Theory]
    [InlineData("abc", "live")]
    [InlineData("456", "rerun")]
    public async Task Non_live_or_non_numeric_streams_are_offline(
        string id, string type)
    {
        var handler = new StubHandler(request => Task.FromResult(
            request.RequestUri!.Host == "id.twitch.tv"
                ? Token()
                : Streams($$"""
                    {"data":[
                      {"id":"{{id}}","user_login":"streamer","type":"{{type}}",
                       "title":"Title","game_name":"Game",
                       "started_at":"2026-11-10T16:30:00Z"}
                    ]}
                    """)));
        TwitchStreamPoller poller = CreatePoller(handler);

        IReadOnlyDictionary<string, StreamObservation> observations =
            await poller.ObserveAsync(["streamer"], CancellationToken.None);

        Assert.IsType<StreamObservation.Offline>(observations["streamer"]);
    }

    [Fact]
    public async Task Observe_logs_a_debug_summary_of_counts_without_channel_names()
    {
        var clock = new FakeTimeProvider(
            new DateTimeOffset(2026, 11, 10, 16, 30, 0, TimeSpan.Zero));
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return Task.FromResult(Token());

            clock.Advance(TimeSpan.FromMilliseconds(250));
            return Task.FromResult(Streams("""
                    {"data":[
                      {"id":"123","user_login":"alpha_streamer","type":"live","title":"Title",
                       "game_name":"Game","started_at":"2026-11-10T16:30:00Z"}
                    ]}
                    """));
        });
        var logs = new ListLoggerProvider();
        using ILoggerFactory factory = TestLogging.Factory(logs);
        TwitchStreamPoller poller = CreatePoller(handler, clock, new PollSchedule(clock), factory);

        await poller.ObserveAsync(["alpha_streamer", "bravo_streamer"], CancellationToken.None);

        CapturedLogEntry summary = Assert.Single(
            logs.Entries, entry => entry.Properties.ContainsKey("ChannelCount"));
        Assert.Equal(LogLevel.Debug, summary.Level);
        Assert.Equal(2, summary.Properties["ChannelCount"]);
        Assert.Equal(1, summary.Properties["LiveCount"]);
        Assert.Equal(1, summary.Properties["OfflineCount"]);
        Assert.Equal(0, summary.Properties["UnknownCount"]);
        Assert.Equal(1, summary.Properties["BatchCount"]);
        Assert.Equal(250d, summary.Properties["ElapsedMs"]);
        Assert.DoesNotContain(logs.Entries, entry =>
            entry.Message.Contains("_streamer", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Information
            && entry.Properties.ContainsKey("ChannelCount"));
    }

    [Fact]
    public async Task A_failed_batch_is_counted_unknown_and_still_warns()
    {
        var handler = new StubHandler(request => Task.FromResult(
            request.RequestUri!.Host == "id.twitch.tv"
                ? Token()
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var logs = new ListLoggerProvider();
        using ILoggerFactory factory = TestLogging.Factory(logs);
        TwitchStreamPoller poller = CreatePoller(handler, factory);

        await poller.ObserveAsync(["one", "two"], CancellationToken.None);

        CapturedLogEntry failure = Assert.Single(
            logs.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.IsType<TwitchApiException>(failure.Exception);
        CapturedLogEntry summary = Assert.Single(
            logs.Entries, entry => entry.Properties.ContainsKey("ChannelCount"));
        Assert.Equal(LogLevel.Debug, summary.Level);
        Assert.Equal(2, summary.Properties["UnknownCount"]);
        Assert.Equal(0, summary.Properties["LiveCount"]);
        // The token acquisition is the only Information line; the poll adds none.
        Assert.All(
            logs.Entries.Where(entry => entry.Level == LogLevel.Information),
            entry => Assert.True(entry.Properties.ContainsKey("ExpiresInSeconds")));
    }

    [Fact]
    public async Task A_network_failure_on_a_batch_warns_in_one_line_without_a_stack()
    {
        var handler = new StubHandler(request => request.RequestUri!.Host == "id.twitch.tv"
            ? Task.FromResult(Token())
            : throw new HttpRequestException(
                "An error occurred while sending the request.",
                new IOException(
                    "Unable to read data from the transport connection.",
                    new SocketException((int)SocketError.ConnectionReset))));
        var logs = new ListLoggerProvider();
        using ILoggerFactory factory = TestLogging.Factory(logs);
        TwitchStreamPoller poller = CreatePoller(handler, factory);

        await poller.ObserveAsync(["one"], CancellationToken.None);

        CapturedLogEntry failure = Assert.Single(
            logs.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Null(failure.Exception);
        Assert.StartsWith("Helix /streams batch failed", failure.Message, StringComparison.Ordinal);
        Assert.Contains("ConnectionReset", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_batch_failure_is_unknown_for_every_login()
    {
        var handler = new StubHandler(request => Task.FromResult(
            request.RequestUri!.Host == "id.twitch.tv"
                ? Token()
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        TwitchStreamPoller poller = CreatePoller(handler);

        IReadOnlyDictionary<string, StreamObservation> observations =
            await poller.ObserveAsync(["one", "two"], CancellationToken.None);

        Assert.All(observations.Values, observation =>
            Assert.IsType<StreamObservation.Unknown>(observation));
    }

    [Fact]
    public async Task Streams_are_requested_in_batches_of_one_hundred()
    {
        var handler = new StubHandler(request => Task.FromResult(
            request.RequestUri!.Host == "id.twitch.tv"
                ? Token()
                : Streams("""{"data":[]}""")));
        TwitchStreamPoller poller = CreatePoller(handler);
        string[] logins = Enumerable.Range(0, 150)
            .Select(index => $"channel_{index}")
            .ToArray();

        IReadOnlyDictionary<string, StreamObservation> observations =
            await poller.ObserveAsync(logins, CancellationToken.None);

        Assert.Equal(150, observations.Count);
        Assert.Equal(2, handler.Requests.Count(request =>
            request.RequestUri!.AbsolutePath.Contains("/helix/streams", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Unauthorized_refreshes_the_token_and_retries_once()
    {
        int streamAttempts = 0;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return Task.FromResult(Token());

            streamAttempts++;
            return Task.FromResult(streamAttempts == 1
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : Streams("""{"data":[]}"""));
        });
        TwitchStreamPoller poller = CreatePoller(handler);

        IReadOnlyDictionary<string, StreamObservation> observations =
            await poller.ObserveAsync(["streamer"], CancellationToken.None);

        Assert.IsType<StreamObservation.Offline>(observations["streamer"]);
        Assert.Equal(2, streamAttempts);
        Assert.Equal(2, handler.Requests.Count(request =>
            request.RequestUri!.Host == "id.twitch.tv"));
    }

    [Fact]
    public async Task A_second_unauthorized_becomes_unknown()
    {
        int streamAttempts = 0;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return Task.FromResult(Token());

            streamAttempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        });
        TwitchStreamPoller poller = CreatePoller(handler);

        IReadOnlyDictionary<string, StreamObservation> observations =
            await poller.ObserveAsync(["streamer"], CancellationToken.None);

        Assert.IsType<StreamObservation.Unknown>(observations["streamer"]);
        Assert.Equal(2, streamAttempts);
    }

    [Fact]
    public async Task User_lookup_returns_the_profile()
    {
        var handler = new StubHandler(request => Task.FromResult(
            request.RequestUri!.Host == "id.twitch.tv"
                ? Token()
                : Json("""
                    {"data":[
                      {"id":"123456","login":"streamer","display_name":"Streamer",
                       "profile_image_url":"https://avatar"}
                    ]}
                    """)));
        TwitchStreamPoller poller = CreatePoller(handler);

        ChannelProfile? profile = await poller.GetUserAsync(
            " Streamer ", CancellationToken.None);

        Assert.NotNull(profile);
        Assert.Equal("123456", profile!.UserId);
        Assert.Equal("Streamer", profile.DisplayName);
        Assert.Equal("https://avatar", profile.AvatarUrl);
        Assert.Contains(handler.Requests, request =>
            request.RequestUri!.Host == "api.twitch.tv"
            && request.Headers.TryGetValues("Client-Id", out IEnumerable<string>? values)
            && values.Single() == "client-id");
    }

    [Fact]
    public async Task User_lookup_returns_null_when_twitch_has_no_user()
    {
        var handler = new StubHandler(request => Task.FromResult(
            request.RequestUri!.Host == "id.twitch.tv"
                ? Token()
                : Json("""{"data":[]}""")));
        TwitchStreamPoller poller = CreatePoller(handler);

        Assert.Null(await poller.GetUserAsync("missing", CancellationToken.None));
    }

    [Fact]
    public async Task User_lookup_surfaces_a_twitch_outage()
    {
        var handler = new StubHandler(request => Task.FromResult(
            request.RequestUri!.Host == "id.twitch.tv"
                ? Token()
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        TwitchStreamPoller poller = CreatePoller(handler);

        await Assert.ThrowsAsync<TwitchApiException>(
            () => poller.GetUserAsync("streamer", CancellationToken.None));
    }

    [Fact]
    public async Task Channel_info_returns_title_and_game()
    {
        var handler = new StubHandler(request => Task.FromResult(
            request.RequestUri!.Host == "id.twitch.tv"
                ? Token()
                : Json("""
                    {"data":[{"title":"Current title","game_name":"Current game"}]}
                    """)));
        TwitchStreamPoller poller = CreatePoller(handler);

        ChannelInfo? info = await poller.GetChannelInfoAsync("123456", CancellationToken.None);

        Assert.NotNull(info);
        Assert.Equal("Current title", info!.Title);
        Assert.Equal("Current game", info.Game);
    }

    [Fact]
    public async Task A_recording_channel_forces_the_short_interval_even_with_full_push_coverage()
    {
        var clock = new TrackingTimeProvider(
            new DateTimeOffset(2026, 11, 10, 16, 30, 0, TimeSpan.Zero));
        var status = new DvrStatus();
        var session = new Session(
            "20261110T163000Z_1", "streamer", "1", clock.GetUtcNow(), "/tmp/session");
        status.Applied(
            "streamer",
            null,
            new DvrState.Recording(
                session,
                new JobId(session.Id, 1),
                new LiveStream("1", "Title", "Game", clock.GetUtcNow(), null),
                Attempt: 0,
                HasMedia: false,
                Streak: 0),
            clock.GetUtcNow());

        var schedule = new PollSchedule(clock);
        schedule.SetPushStatus(PushStatus.AllConnected);

        int polls = 0;
        var firstPoll = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPoll = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return Task.FromResult(Token());

            int poll = Interlocked.Increment(ref polls);
            if (poll == 1)
                firstPoll.TrySetResult();
            else if (poll == 2)
                secondPoll.TrySetResult();

            return Task.FromResult(Streams("""{"data":[]}"""));
        });

        var factory = new StubHttpClientFactory(handler);
        var options = Options.Create(new TwitchOptions
        {
            ClientId = "client-id",
            ClientSecret = "client-secret",
            PollIntervalSeconds = 30,
            PollIntervalWithEventSubSeconds = 300,
        });
        var poller = new TwitchStreamPoller(
            factory,
            new TwitchTokenProvider(
                factory, options, clock, NullLogger<TwitchTokenProvider>.Instance),
            schedule,
            status,
            options,
            clock,
            NullLogger<TwitchStreamPoller>.Instance,
            _telemetry.Value);

        using var stop = new CancellationTokenSource();
        Task run = poller.RunAsync(
            () => ["streamer"],
            (_, _, _) => ValueTask.CompletedTask,
            stop.Token);

        await firstPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // The handler runs before the poller schedules its wait; advancing before that timer
        // exists would leave it due 30 s after the advanced time.
        Assert.Equal(TimeSpan.FromSeconds(30), await NextTimerAsync(clock));
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(1, Volatile.Read(ref polls));

        clock.Advance(TimeSpan.FromSeconds(1));
        await secondPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));

        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Nudge_wakes_the_run_loop_for_an_immediate_poll()
    {
        int polls = 0;
        var firstPoll = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPoll = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return Task.FromResult(Token());

            int poll = Interlocked.Increment(ref polls);
            if (poll == 1)
                firstPoll.TrySetResult();
            else if (poll == 2)
                secondPoll.TrySetResult();

            return Task.FromResult(Streams("""{"data":[]}"""));
        });
        TwitchStreamPoller poller = CreatePoller(handler);

        using var stop = new CancellationTokenSource();
        Task run = poller.RunAsync(
            () => ["streamer"],
            (_, _, _) => ValueTask.CompletedTask,
            stop.Token);

        await firstPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
        poller.Nudge();
        await secondPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));

        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_successful_poll_records_its_round_trip_and_a_failed_one_does_not()
    {
        var clock = new TrackingTimeProvider(
            new DateTimeOffset(2026, 11, 10, 16, 30, 0, TimeSpan.Zero));
        var schedule = new PollSchedule(clock);
        int polls = 0;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return Task.FromResult(Token());

            if (Interlocked.Increment(ref polls) == 1)
            {
                clock.Advance(TimeSpan.FromMilliseconds(180));
                return Task.FromResult(Streams("""{"data":[]}"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });
        TwitchStreamPoller poller = CreatePoller(handler, clock, schedule);

        using var stop = new CancellationTokenSource();
        Task run = poller.RunAsync(
            () => ["streamer"],
            (_, _, _) => ValueTask.CompletedTask,
            stop.Token);

        await WaitUntilAsync(() => schedule.LastSuccessfulPollAt is not null);
        DateTimeOffset succeededAt = schedule.LastSuccessfulPollAt!.Value;
        Assert.Equal(TimeSpan.FromMilliseconds(180), schedule.LastApiRoundTrip);

        // The round is recorded before the poller schedules its wait; advance only once the
        // interval timer exists, or it would be due 60 s after the advanced time.
        Assert.Equal(TimeSpan.FromSeconds(60), await NextTimerAsync(clock));
        clock.Advance(TimeSpan.FromSeconds(60));
        await WaitUntilAsync(() => schedule.LastPollAt > succeededAt);
        Assert.True(Volatile.Read(ref polls) >= 2, "the second poll reached Helix");
        Assert.Equal(succeededAt, schedule.LastSuccessfulPollAt);
        Assert.Equal(TimeSpan.FromMilliseconds(180), schedule.LastApiRoundTrip);

        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static Task<TimeSpan> NextTimerAsync(TrackingTimeProvider clock) =>
        clock.CreatedTimers.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not met within 5 s");
            await Task.Delay(10);
        }
    }

    private TwitchStreamPoller CreatePoller(
        StubHandler handler, ILoggerFactory? logs = null)
    {
        var clock = new FakeTimeProvider(
            new DateTimeOffset(2026, 11, 10, 16, 30, 0, TimeSpan.Zero));
        return CreatePoller(handler, clock, new PollSchedule(clock), logs);
    }

    private TwitchStreamPoller CreatePoller(
        StubHandler handler,
        TimeProvider clock,
        PollSchedule schedule,
        ILoggerFactory? logs = null)
    {
        logs ??= NullLoggerFactory.Instance;
        var factory = new StubHttpClientFactory(handler);
        var options = Options.Create(new TwitchOptions
        {
            ClientId = "client-id",
            ClientSecret = "client-secret",
            PollIntervalSeconds = 60,
        });
        return new TwitchStreamPoller(
            factory,
            new TwitchTokenProvider(
                factory, options, clock, logs.CreateLogger<TwitchTokenProvider>()),
            schedule,
            new DvrStatus(),
            options,
            clock,
            logs.CreateLogger<TwitchStreamPoller>(),
            _telemetry.Value);
    }

    private static HttpResponseMessage Token() =>
        Json("""{"access_token":"token","expires_in":3600}""");

    private static HttpResponseMessage Streams(string body) => Json(body);

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
}
