using Microsoft.Extensions.Http.Resilience;
using Polly;
using StreamKeepr.Infrastructure.Emotes;
using StreamKeepr.Infrastructure.Twitch;

namespace StreamKeepr.Infrastructure.Http;

/// <summary>
/// Registers the named outbound HTTP clients. This is the one place their base addresses and
/// resilience policy are defined.
/// </summary>
/// <remarks>
/// Helix and the emote providers share one standard resilience pipeline (issue #352): it
/// retries transport failures, timeouts, 408, 429 and 5xx on safe methods, and opens a circuit
/// when a provider keeps failing. 401 and 403 are never retried and never count toward the
/// circuit, because the callers' token-refresh retries must see them. The Auth client has no
/// pipeline: its calls are token POSTs, and a circuit there would block every Helix call.
/// </remarks>
internal static class OutboundHttpClients
{
    private const int MaxRetryAttempts = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);
    // Keeps one request within the default 30 s poll interval.
    private static readonly TimeSpan TotalRequestTimeout = TimeSpan.FromSeconds(30);
    private const double BreakerFailureRatio = 0.5;
    // Twitch traffic is light (a poll every 30 s plus bursts of emote and badge fetches), so
    // the breaker's default throughput of 100 would never trip.
    private const int BreakerMinimumThroughput = 5;
    // The handler requires at least twice the attempt timeout.
    private static readonly TimeSpan BreakerSamplingDuration = TimeSpan.FromSeconds(60);
    // Shorter than one poll interval, so the poller is never blind for a whole round.
    private static readonly TimeSpan BreakerDuration = TimeSpan.FromSeconds(15);
    // Bounds how long a connection opened on an old network route can stay pooled.
    private static readonly TimeSpan PooledConnectionLifetime = TimeSpan.FromMinutes(5);

    public static IServiceCollection AddOutboundHttpClients(this IServiceCollection services)
    {
        services.AddHttpClient(TwitchHttpClients.Auth, client =>
            client.BaseAddress = new Uri("https://id.twitch.tv/"));

        services.AddHttpClient(TwitchHttpClients.Helix, client =>
                client.BaseAddress = new Uri("https://api.twitch.tv/"))
            .AddOutboundResilience();

        services.AddHttpClient(EmoteHttpClients.Bttv, client =>
                client.BaseAddress = new Uri(EmoteHttpClients.BttvBaseAddress))
            .AddOutboundResilience();

        services.AddHttpClient(EmoteHttpClients.SevenTv, client =>
                client.BaseAddress = new Uri(EmoteHttpClients.SevenTvBaseAddress))
            .AddOutboundResilience();

        services.AddHttpClient(EmoteHttpClients.Ffz, client =>
                client.BaseAddress = new Uri(EmoteHttpClients.FfzBaseAddress))
            .AddOutboundResilience();

        return services;
    }

    private static void AddOutboundResilience(this IHttpClientBuilder builder)
    {
        builder.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = PooledConnectionLifetime,
        });

        builder.AddStandardResilienceHandler(options =>
        {
            options.Retry.MaxRetryAttempts = MaxRetryAttempts;
            options.Retry.BackoffType = DelayBackoffType.Exponential;
            options.Retry.UseJitter = true;
            options.Retry.Delay = RetryDelay;
            options.Retry.MaxDelay = MaxRetryDelay;
            // A retried conduit or subscription POST could create a duplicate; the callers
            // already reconcile that state themselves.
            options.Retry.DisableForUnsafeHttpMethods();

            options.AttemptTimeout.Timeout = AttemptTimeout;
            options.TotalRequestTimeout.Timeout = TotalRequestTimeout;

            options.CircuitBreaker.FailureRatio = BreakerFailureRatio;
            options.CircuitBreaker.MinimumThroughput = BreakerMinimumThroughput;
            options.CircuitBreaker.SamplingDuration = BreakerSamplingDuration;
            options.CircuitBreaker.BreakDuration = BreakerDuration;
            options.CircuitBreaker.ShouldHandle = args => ValueTask.FromResult(
                !IsLimitRefusal(args.Outcome.Result, args.Context.GetRequestMessage())
                && HttpClientResiliencePredicates.IsTransient(args.Outcome));
        });
    }

    /// <summary>
    /// A 429 on a POST, PATCH or DELETE means a Twitch limit was reached (for example the
    /// conduit limit), not that the service is failing, so it must not open the shared circuit.
    /// </summary>
    private static bool IsLimitRefusal(HttpResponseMessage? response, HttpRequestMessage? request) =>
        response?.StatusCode == System.Net.HttpStatusCode.TooManyRequests
        && request?.Method is { } method
        && (method == HttpMethod.Post || method == HttpMethod.Patch || method == HttpMethod.Delete);
}
