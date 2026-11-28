using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Http;
using StreamKeepr.Infrastructure.Runtime;
using StreamKeepr.Infrastructure.Telemetry;

namespace StreamKeepr.Infrastructure.Twitch;

/// <summary>
/// Polls Helix <c>/streams</c> for every watched channel in batches of 100 and resolves
/// profiles through <c>/users</c>. Any batch failure becomes Unknown; it never finalizes a
/// recording.
/// </summary>
public sealed class TwitchStreamPoller(
    IHttpClientFactory httpFactory,
    TwitchTokenProvider tokens,
    PollSchedule schedule,
    DvrStatus status,
    IOptions<TwitchOptions> options,
    TimeProvider clock,
    ILogger<TwitchStreamPoller> logger,
    StreamKeeprTelemetry telemetry) : IStreamPoller
{
    private const int StreamsBatchSize = 100;

    public async Task RunAsync(
        Func<IReadOnlyList<string>> logins,
        StreamObservationRoute route,
        CancellationToken ct)
    {
        // The poll loop is a background root. A coordinator can be started from an HTTP
        // request, so clear any ambient activity before creating the poll span.
        Activity? ambient = null;
        if (telemetry.Enabled)
        {
            ambient = Activity.Current;
            Activity.Current = null;
        }
        try
        {
            TimeSpan normal = TimeSpan.FromSeconds(options.Value.PollIntervalSeconds);
            TimeSpan withPush = TimeSpan.FromSeconds(
                options.Value.PollIntervalWithEventSubSeconds);

            while (!ct.IsCancellationRequested)
            {
                IReadOnlyList<string> channels = logins()
                    .Where(TwitchLogin.IsValid)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();

                bool succeeded = true;
                TimeSpan? roundTrip = null;
                string outcome = "ok";
                int batches = 0;

                using (Activity? activity = telemetry.Enabled
                    ? telemetry.ActivitySource.StartActivity(
                        "streamkeepr.twitch.poll", ActivityKind.Internal, parentContext: default)
                    : null)
                {
                    activity?.SetTag("channels.count", channels.Count);

                    if (channels.Count > 0)
                    {
                        batches = (channels.Count + StreamsBatchSize - 1) / StreamsBatchSize;
                        long started = clock.GetTimestamp();
                        IReadOnlyDictionary<string, StreamObservation> observed =
                            await ObserveAsync(channels, ct);

                        int unknown = observed.Values.Count(
                            observation => observation is StreamObservation.Unknown);
                        succeeded = unknown == 0;
                        outcome = succeeded ? "ok"
                            : unknown == observed.Count ? "failed"
                            : "partial";

                        if (succeeded)
                            roundTrip = clock.GetElapsedTime(started);

                        foreach ((string login, StreamObservation observation) in observed)
                            await route(login, observation, ct);
                    }

                    activity?.SetTag("poll.batch_count", batches);
                    activity?.SetTag("poll.outcome", outcome);

                    // Only a round where every batch failed is a failure; a partial round is
                    // an expected degraded outcome and keeps the status Unset.
                    if (outcome == "failed")
                        activity?.SetStatus(ActivityStatusCode.Error);
                }

                bool recording = status.Current.Values.Any(
                    snapshot => snapshot.State is DvrState.Recording
                        or DvrState.WaitingToRetry);

                schedule.Polled(succeeded, roundTrip);
                await schedule.WaitAsync(
                    normal, recording ? normal : withPush, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Host shutdown.
        }
        finally
        {
            if (telemetry.Enabled)
                Activity.Current = ambient;
        }
    }

    /// <summary>
    /// One /streams request per 100 logins; a batch failure is Unknown for that batch. Ends with
    /// a <c>Debug</c> summary of counts only: channel names never reach the summary.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, StreamObservation>> ObserveAsync(
        IReadOnlyList<string> logins, CancellationToken ct)
    {
        var result = new Dictionary<string, StreamObservation>(StringComparer.Ordinal);
        long started = clock.GetTimestamp();
        int batches = 0, liveCount = 0, unknownCount = 0;

        foreach (string[] batch in logins.Chunk(StreamsBatchSize))
        {
            batches++;
            Dictionary<string, LiveStream>? live;
            try
            {
                live = await LiveStreamsAsync(batch, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogBatchFailure(ex);
                live = null;
            }

            foreach (string login in batch)
            {
                result[login] = live is null
                    ? new StreamObservation.Unknown("Helix request failed")
                    : live.TryGetValue(login, out LiveStream? stream)
                        ? new StreamObservation.Live(stream)
                        : new StreamObservation.Offline();
            }

            if (live is null)
                unknownCount += batch.Length;
            else
                liveCount += live.Count;
        }

        logger.LogDebug(
            "Polled {ChannelCount} channels in {BatchCount} Helix batches after {ElapsedMs:F0} ms: "
            + "{LiveCount} live, {OfflineCount} offline, {UnknownCount} unknown.",
            result.Count,
            batches,
            clock.GetElapsedTime(started).TotalMilliseconds,
            liveCount,
            result.Count - liveCount - unknownCount,
            unknownCount);
        return result;
    }

    public async Task<ChannelProfile?> GetUserAsync(string login, CancellationToken ct)
    {
        login = TwitchLogin.Normalize(login);
        HelixUsersResponse? payload = await GetHelixAsync(
            $"helix/users?login={Uri.EscapeDataString(login)}",
            TwitchJsonContext.Default.HelixUsersResponse,
            ct);

        HelixUser? user = payload?.Data?.FirstOrDefault();
        return user is null
            ? null
            : new ChannelProfile(
                user.Id, user.DisplayName, user.ProfileImageUrl);
    }

    /// <summary>Current title/game from Helix /channels, used after a push notification.</summary>
    public async Task<ChannelInfo?> GetChannelInfoAsync(
        string broadcasterId, CancellationToken ct)
    {
        HelixChannelsResponse? payload = await GetHelixAsync(
            $"helix/channels?broadcaster_id={Uri.EscapeDataString(broadcasterId)}",
            TwitchJsonContext.Default.HelixChannelsResponse,
            ct);

        HelixChannel? channel = payload?.Data?.FirstOrDefault();
        return channel is null
            ? null
            : new ChannelInfo(channel.Title, channel.GameName);
    }

    public void Nudge() => schedule.Nudge();

    private async Task<Dictionary<string, LiveStream>?> LiveStreamsAsync(
        IReadOnlyList<string> batch, CancellationToken ct)
    {
        string query = string.Join(
            '&',
            batch.Select(login => $"user_login={Uri.EscapeDataString(login)}"));

        HelixStreamsResponse? payload;
        try
        {
            payload = await GetHelixAsync(
                $"helix/streams?first=100&{query}",
                TwitchJsonContext.Default.HelixStreamsResponse,
                ct);
        }
        catch (TwitchApiException ex)
        {
            LogBatchFailure(ex);
            return null;
        }

        if (payload is null)
            return null;

        return (payload.Data ?? [])
            .Where(stream => stream.Type == "live" && TwitchStreamId.IsNumeric(stream.Id))
            .ToDictionary(
                stream => stream.UserLogin,
                stream => new LiveStream(
                    stream.Id,
                    stream.Title,
                    stream.GameName,
                    stream.StartedAt,
                    stream.ThumbnailUrl,
                    stream.ViewerCount),
                StringComparer.Ordinal);
    }

    /// <summary>
    /// An expected network failure is one Warning line; anything else keeps its stack.
    /// </summary>
    private void LogBatchFailure(Exception ex)
    {
        if (NetworkFailure.TryDescribe(ex, out string? reason))
            logger.LogWarning("Helix /streams batch failed: {Reason}", reason);
        else
            logger.LogWarning(ex, "Helix /streams batch failed.");
    }

    private async Task<T?> GetHelixAsync<T>(
        string relativeUri,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        CancellationToken ct)
        where T : class
    {
        using HttpClient http = httpFactory.CreateClient(TwitchHttpClients.Helix);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                string token = await tokens.GetAsync(ct);

                using var request = new HttpRequestMessage(HttpMethod.Get, relativeUri);
                request.Headers.Add("Client-Id", options.Value.ClientId);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

                using HttpResponseMessage response = await http.SendAsync(request, ct);

                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    tokens.Invalidate(token);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new TwitchApiException(
                        $"Twitch returned HTTP {(int)response.StatusCode}.");
                }

                return await response.Content.ReadFromJsonAsync(typeInfo, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (TwitchApiException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new TwitchApiException("Twitch request failed.", ex);
            }
        }

        return null;
    }

}
