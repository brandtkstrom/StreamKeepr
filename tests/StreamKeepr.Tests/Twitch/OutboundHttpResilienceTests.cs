using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Configuration;
using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Emotes;
using StreamKeepr.Infrastructure.Http;
using StreamKeepr.Infrastructure.Runtime;
using StreamKeepr.Infrastructure.Twitch;
using StreamKeepr.Tests.Hosting;
using StreamKeepr.Tests.Telemetry;

namespace StreamKeepr.Tests.Twitch;

/// <summary>
/// The outbound clients as the app registers them, with only the primary handler stubbed and
/// the retry delays zeroed so the suite stays fast.
/// </summary>
public sealed class OutboundHttpResilienceTests : IDisposable
{
    private readonly TestTelemetry _telemetry = new();
    private ServiceProvider? _services;

    public void Dispose()
    {
        _services?.Dispose();
        _telemetry.Dispose();
    }

    [Fact]
    public async Task A_stale_connection_on_a_helix_get_is_retried_and_the_poll_succeeds()
    {
        int streamAttempts = 0;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return Task.FromResult(Token());

            return ++streamAttempts == 1
                ? throw ConnectionReset()
                : Task.FromResult(Json("""{"data":[]}"""));
        });
        TwitchStreamPoller poller = CreatePoller(handler);

        IReadOnlyDictionary<string, StreamObservation> observations =
            await poller.ObserveAsync(["streamer"], CancellationToken.None);

        Assert.IsType<StreamObservation.Offline>(observations["streamer"]);
        Assert.Equal(2, streamAttempts);
    }

    [Fact]
    public async Task A_server_error_on_a_helix_get_is_retried_and_the_poll_succeeds()
    {
        int streamAttempts = 0;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return Task.FromResult(Token());

            return Task.FromResult(++streamAttempts == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Json("""{"data":[]}"""));
        });
        TwitchStreamPoller poller = CreatePoller(handler);

        IReadOnlyDictionary<string, StreamObservation> observations =
            await poller.ObserveAsync(["streamer"], CancellationToken.None);

        Assert.IsType<StreamObservation.Offline>(observations["streamer"]);
        Assert.Equal(2, streamAttempts);
    }

    [Fact]
    public async Task A_persistent_transport_failure_is_tried_four_times_then_becomes_unknown()
    {
        int streamAttempts = 0;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return Task.FromResult(Token());

            streamAttempts++;
            throw ConnectionReset();
        });
        TwitchStreamPoller poller = CreatePoller(handler);

        IReadOnlyDictionary<string, StreamObservation> observations =
            await poller.ObserveAsync(["streamer"], CancellationToken.None);

        Assert.IsType<StreamObservation.Unknown>(observations["streamer"]);
        Assert.Equal(4, streamAttempts);
    }

    [Fact]
    public async Task A_server_error_is_retried_by_the_pipeline_alone()
    {
        int streamAttempts = 0;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return Task.FromResult(Token());

            streamAttempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });
        TwitchStreamPoller poller = CreatePoller(handler);

        IReadOnlyDictionary<string, StreamObservation> observations =
            await poller.ObserveAsync(["streamer"], CancellationToken.None);

        // One request and three pipeline retries; the poller adds no 5xx retry of its own.
        Assert.IsType<StreamObservation.Unknown>(observations["streamer"]);
        Assert.Equal(4, streamAttempts);
    }

    [Fact]
    public async Task A_post_that_fails_in_transport_is_not_retried()
    {
        int attempts = 0;
        var handler = new StubHandler(_ =>
        {
            attempts++;
            throw ConnectionReset();
        });
        using HttpClient http = CreateFactory(handler).CreateClient(TwitchHttpClients.Helix);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            http.PostAsync("helix/eventsub/subscriptions", new StringContent("{}")));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Unauthorized_is_left_to_the_token_refresh_and_never_opens_the_circuit()
    {
        bool reject = true;
        int streamAttempts = 0;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return Task.FromResult(Token());

            streamAttempts++;
            return Task.FromResult(reject
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : Json("""{"data":[]}"""));
        });
        TwitchStreamPoller poller = CreatePoller(handler);

        for (int round = 0; round < 5; round++)
        {
            await poller.ObserveAsync(["streamer"], CancellationToken.None);
            // The pipeline sends each 401 once; only the poller's token refresh retries.
            Assert.Equal(2 * (round + 1), streamAttempts);
        }

        reject = false;
        IReadOnlyDictionary<string, StreamObservation> observations =
            await poller.ObserveAsync(["streamer"], CancellationToken.None);

        Assert.IsType<StreamObservation.Offline>(observations["streamer"]);
    }

    [Fact]
    public async Task Conduit_limit_refusals_never_open_the_helix_circuit()
    {
        bool limitReached = true;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return Task.FromResult(Token());

            if (request.Method == HttpMethod.Post)
            {
                return Task.FromResult(limitReached
                    ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Content = new StringContent(
                            """{"message":"conduit limit reached"}""",
                            Encoding.UTF8,
                            "application/json"),
                    }
                    : Json("""{"data":[{"id":"conduit-1","shard_count":1}]}"""));
            }

            return Task.FromResult(Json("""{"data":[]}"""));
        });
        IHttpClientFactory factory = CreateFactory(handler);
        var options = TwitchOptions();
        var api = new EventSubConduitApi(
            factory,
            new TwitchTokenProvider(
                factory, options, TimeProvider.System, NullLogger<TwitchTokenProvider>.Instance),
            options,
            NullLogger<EventSubConduitApi>.Instance);

        for (int round = 0; round < 10; round++)
        {
            TwitchApiException refusal = await Assert.ThrowsAsync<TwitchApiException>(() =>
                api.CreateConduitAsync(CancellationToken.None));
            Assert.Contains("conduit limit reached", refusal.Message, StringComparison.Ordinal);
        }

        limitReached = false;
        Assert.Equal("conduit-1", await api.CreateConduitAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Repeated_server_errors_open_the_circuit_and_the_poll_stays_unknown()
    {
        int streamAttempts = 0;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "id.twitch.tv")
                return Task.FromResult(Token());

            streamAttempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });
        TwitchStreamPoller poller = CreatePoller(handler);

        await poller.ObserveAsync(["streamer"], CancellationToken.None);
        await poller.ObserveAsync(["streamer"], CancellationToken.None);
        int attemptsBeforeOpen = streamAttempts;

        IReadOnlyDictionary<string, StreamObservation> observations =
            await poller.ObserveAsync(["streamer"], CancellationToken.None);

        Assert.IsType<StreamObservation.Unknown>(observations["streamer"]);
        Assert.Equal(attemptsBeforeOpen, streamAttempts);
    }

    private static IOptions<TwitchOptions> TwitchOptions() =>
        Options.Create(new TwitchOptions
        {
            ClientId = "client-id",
            ClientSecret = "client-secret",
        });

    private IHttpClientFactory CreateFactory(HttpMessageHandler handler)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOutboundHttpClients();
        foreach (string name in new[]
                 {
                     TwitchHttpClients.Auth, TwitchHttpClients.Helix,
                     EmoteHttpClients.Bttv, EmoteHttpClients.SevenTv, EmoteHttpClients.Ffz,
                 })
        {
            services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => handler);
        }

        services.WithoutRetryDelays();

        _services = services.BuildServiceProvider();
        return _services.GetRequiredService<IHttpClientFactory>();
    }

    private TwitchStreamPoller CreatePoller(HttpMessageHandler handler)
    {
        IHttpClientFactory factory = CreateFactory(handler);
        var clock = new FakeTimeProvider(
            new DateTimeOffset(2026, 11, 28, 16, 18, 0, TimeSpan.Zero));
        var options = Options.Create(new TwitchOptions
        {
            ClientId = "client-id",
            ClientSecret = "client-secret",
        });
        return new TwitchStreamPoller(
            factory,
            new TwitchTokenProvider(
                factory, options, clock, NullLogger<TwitchTokenProvider>.Instance),
            new PollSchedule(clock),
            new DvrStatus(),
            options,
            clock,
            NullLogger<TwitchStreamPoller>.Instance,
            _telemetry.Value);
    }

    private static HttpRequestException ConnectionReset() =>
        new("An error occurred while sending the request.",
            new IOException(
                "Unable to read data from the transport connection.",
                new SocketException((int)SocketError.ConnectionReset)));

    private static HttpResponseMessage Token() =>
        Json("""{"access_token":"token","expires_in":3600}""");

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
}
