using System.Globalization;
using System.Text.Json;
using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Runtime;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Infrastructure.Telemetry;

namespace StreamKeepr.Infrastructure.Twitch;

/// <summary>
/// EventSub client core. It runs the WebSocket session loop (keepalive, reconnect handoff,
/// backoff), dedupes and routes notifications to the channel coordinator, and recovers from
/// disconnects. The <see cref="IEventSubBinding"/> decides how a session authenticates and
/// subscribes: a user-token WebSocket or a conduit shard.
/// </summary>
public sealed class EventSubClient(
    IEventSubSocketFactory socketFactory,
    IEventSubBinding binding,
    ChannelStore channels,
    IStreamPoller poller,
    PollSchedule schedule,
    IRetryJitter jitter,
    TimeProvider clock,
    IRecordedBroadcastStarts recordedStarts,
    ILogger<EventSubClient> logger,
    StreamKeeprTelemetry telemetry) : IEventSubClient
{
    private static readonly Uri BaseUri = new("wss://eventsub.wss.twitch.tv/ws");
    private static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan KeepaliveGrace = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultKeepalive = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan BurstDuration = TimeSpan.FromMinutes(3);

    // Twitch closes the old connection (4004) 30 s after session_reconnect.
    private static readonly TimeSpan ReconnectGrace = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ChannelInfoTimeout = TimeSpan.FromSeconds(5);

    private const int RecentMessageIdCapacity = 256;

    // All EventSub message handling is serialized by RunSessionAsync, including
    // the old/new socket overlap during a reconnect handoff. No lock is needed.
    private readonly HashSet<string> _recentMessageIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _recentMessageIdsOrder = new();

    public string Transport => binding.Transport;

    public async Task RunAsync(StreamObservationRoute route, CancellationToken ct)
    {
        var backoff = new Backoff(jitter);

        // Setup retries are reconnect attempts only once a session has existed; failed
        // first connects are not reconnects.
        bool hadSession = false;

        while (!ct.IsCancellationRequested)
        {
            IEventSubSessionBinding? session;
            try
            {
                session = await binding.BeginSessionAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogEventSub(
                    LogLevel.Warning, ex, "could not start a session; polling continues.");
                if (hadSession)
                    telemetry.EventSubReconnectAttempt(Transport);
                schedule.SetPushStatus(PushStatus.Reconnecting);
                if (!await BackoffAsync(backoff, $"session setup failed: {ex.GetType().Name}", ct))
                    break;
                continue;
            }

            if (session is null)
            {
                // The binding already waited (for an admin token or a resolved channel).
                backoff.Reset();
                continue;
            }

            // Setup succeeded, but no subscription delivers until the session welcomes us.
            hadSession = true;
            schedule.SetPushStatus(PushStatus.Reconnecting);

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            string? restartReason = null;
            void Restart(string reason)
            {
                restartReason ??= reason;
                sessionCts.Cancel();
            }

            void ChannelsChanged() => Restart("watched channels changed");
            void BindingRestart() => Restart("binding requested a restart");

            channels.SubscriptionsChanged += ChannelsChanged;
            binding.RestartRequested += BindingRestart;

            var state = new SessionState();

            // Set when the session ended with a Warning, which already names the cause.
            string? failure = null;
            try
            {
                await RunSessionAsync(session, route, BaseUri, state, sessionCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (sessionCts.IsCancellationRequested)
            {
                // Channel/binding change: reconnect and recompute subscriptions.
            }
            catch (EventSubRestartException ex)
            {
                failure = ex.Message;
                LogEventSub(LogLevel.Warning, "restart: {Reason}.", ex.Message);
            }
            catch (Exception ex)
            {
                failure = $"session failed: {ex.GetType().Name}";
                LogEventSub(LogLevel.Warning, ex, "session failed.");
            }
            finally
            {
                channels.SubscriptionsChanged -= ChannelsChanged;
                binding.RestartRequested -= BindingRestart;
                schedule.SetPushStatus(PushStatus.Reconnecting);

                if (!ct.IsCancellationRequested && !sessionCts.IsCancellationRequested)
                    telemetry.EventSubReconnectAttempt(Transport);
            }

            if (state.HadSubscriptions)
                backoff.Reset();

            if (ct.IsCancellationRequested)
                break;

            // A voluntary restart (channel or binding change) reconnects without backoff.
            if (sessionCts.IsCancellationRequested)
            {
                LogEventSub(
                    LogLevel.Information,
                    "session closed: {Reason}.",
                    restartReason ?? "restart requested");
                LogEventSub(LogLevel.Debug, "reconnecting immediately.");
                backoff.Reset();
                continue;
            }

            if (failure is null)
            {
                failure = state.CloseReason is { } closeReason
                    ? $"connection closed by Twitch ({closeReason})"
                    : "connection closed by Twitch";
                LogEventSub(LogLevel.Information, "session closed: {Reason}.", failure);
            }

            if (!await BackoffAsync(backoff, failure, ct))
                break;
        }
    }

    private void LogEventSub(LogLevel level, string message, params object?[] args) =>
        LogEventSub(level, exception: null, message, args);

    /// <summary>
    /// Logs with the transport first and, when the binding uses a conduit, its ID last.
    /// <paramref name="message"/> is a template fragment that follows "EventSub {Transport} ".
    /// </summary>
    private void LogEventSub(
        LogLevel level, Exception? exception, string message, params object?[] args)
    {
        if (binding.ConduitId is { } conduitId)
        {
            logger.Log(
                level,
                exception,
                "EventSub {Transport} " + message + " Conduit {ConduitId}.",
                [binding.Transport, .. args, conduitId]);
            return;
        }

        logger.Log(level, exception, "EventSub {Transport} " + message, [binding.Transport, .. args]);
    }

    /// <returns>False when <paramref name="ct"/> was cancelled during the delay.</returns>
    private async Task<bool> BackoffAsync(Backoff backoff, string reason, CancellationToken ct)
    {
        TimeSpan delay = backoff.Next();

        // Start the timer before logging, so the line is never ahead of the wait it announces.
        Task wait = Task.Delay(delay, clock, ct);
        LogEventSub(
            LogLevel.Information,
            "reconnecting in {Delay} (attempt {RetryAttempt}): {Reason}.",
            delay,
            backoff.Attempt,
            reason);
        try
        {
            await wait;
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task RunSessionAsync(
        IEventSubSessionBinding session,
        StreamObservationRoute route,
        Uri uri,
        SessionState state,
        CancellationToken ct)
    {
        IEventSubSocket socket = socketFactory.Create();
        ReconnectHandoff? handoff = null;
        bool socketOpen = true;
        try
        {
            using var connectTimeout = new CancellationTokenSource(ConnectTimeout, clock);
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(
                ct, connectTimeout.Token);
            await socket.ConnectAsync(uri, connectCts.Token);
            LogEventSub(
                LogLevel.Information,
                "connected to {Uri}; waiting for session_welcome.",
                uri.GetLeftPart(UriPartial.Path));

            while (!ct.IsCancellationRequested)
            {
                string? message;
                using (var receiveCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    Task<string?>? receive = socketOpen
                        ? socket.ReceiveTextAsync(receiveCts.Token)
                        : null;

                    // During a handoff the reconnect grace period replaces the keepalive
                    // watchdog: Twitch does not promise keepalives on the old socket then.
                    Task watchdog = handoff?.Deadline
                        ?? Task.Delay(state.Keepalive + KeepaliveGrace, clock, timeoutCts.Token);

                    // Order matters when several are already complete: drain the old socket
                    // first, then prefer a finished handoff over an expired deadline.
                    var waits = new List<Task>(3);
                    if (receive is not null)
                        waits.Add(receive);
                    if (handoff is not null)
                        waits.Add(handoff.Welcomed);
                    waits.Add(watchdog);

                    Task first = await Task.WhenAny(waits);
                    await timeoutCts.CancelAsync();

                    if (first == receive)
                    {
                        message = await receive;
                    }
                    else if (receive is { IsCompletedSuccessfully: true }
                        && receive.Result is not null)
                    {
                        // The old socket delivered a message at the same instant as the
                        // watchdog; drain it before considering the timeout.
                        message = receive.Result;
                    }
                    else
                    {
                        Task? observed = null;
                        if (receive is not null)
                        {
                            await receiveCts.CancelAsync();
                            observed = ObserveAsync(receive);
                        }

                        // Cancelling ct also completes the watchdog, so it can win WhenAny. That
                        // is a requested restart, not a keepalive or handoff timeout. Check before
                        // waiting for a socket that may acknowledge cancellation slowly.
                        ct.ThrowIfCancellationRequested();
                        if (observed is not null)
                            await observed;

                        if (handoff is null)
                            throw new EventSubRestartException("keepalive timeout");

                        if (!handoff.Welcomed.IsCompleted)
                            throw new EventSubRestartException("reconnect handoff timed out");

                        // Throws when the new socket failed; the session then restarts fresh.
                        (string newSessionId, TimeSpan? keepalive) = await handoff.Welcomed;
                        state.Keepalive = keepalive ?? state.Keepalive;

                        // Bind the new session while the old socket is still open.
                        await session.OnReconnectedAsync(newSessionId, ct);

                        IEventSubSocket old = socket;
                        socket = await handoff.TakeSocketAsync();
                        socketOpen = true;
                        await handoff.DisposeAsync();
                        handoff = null;
                        await old.DisposeAsync();
                        LogEventSub(
                            LogLevel.Information,
                            "reconnect handoff complete; closed the old connection.");
                        continue;
                    }
                }

                if (message is not null)
                    schedule.EventSubMessageReceived();

                if (message is null)
                {
                    if (handoff is null)
                    {
                        state.CloseReason = socket.CloseReason;
                        return;
                    }

                    // Twitch closed the old socket first; keep waiting for the new welcome.
                    socketOpen = false;
                    continue;
                }

                Uri? reconnectUrl = await HandleMessageAsync(message, session, route, state, ct);
                if (reconnectUrl is null)
                    continue;

                if (handoff is not null)
                {
                    logger.LogInformation(
                        "Ignoring a second session_reconnect during a reconnect handoff.");
                    continue;
                }

                handoff = StartHandoff(reconnectUrl, ct);
                LogEventSub(
                    LogLevel.Information,
                    "reconnecting to {Uri}; the old connection stays open until session_welcome.",
                    reconnectUrl.GetLeftPart(UriPartial.Path));
            }
        }
        finally
        {
            if (handoff is not null)
                await handoff.DisposeAsync();
            await socket.DisposeAsync();
        }
    }

    /// <summary>
    /// Opens the reconnect socket and waits for its <c>session_welcome</c>, while the caller keeps
    /// reading the old socket. The binding decides what the new session needs: WebSocket
    /// subscriptions move with it; a conduit shard is rebound.
    /// </summary>
    private ReconnectHandoff StartHandoff(Uri reconnectUrl, CancellationToken ct)
    {
        telemetry.EventSubReconnectAttempt(Transport);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            Task deadline = Task.Delay(ReconnectGrace, clock, cts.Token);
            IEventSubSocket socket = socketFactory.Create();
            Task<(string SessionId, TimeSpan? Keepalive)> welcomed =
                ReceiveHandoffWelcomeAsync(socket, reconnectUrl, cts.Token);
            return new ReconnectHandoff(socket, welcomed, deadline, cts, ObserveAsync);
        }
        catch
        {
            cts.Dispose();
            throw;
        }
    }

    /// <returns>
    /// The new session's ID and keepalive; the keepalive is null when the welcome does not state one.
    /// </returns>
    private async Task<(string SessionId, TimeSpan? Keepalive)> ReceiveHandoffWelcomeAsync(
        IEventSubSocket socket, Uri reconnectUrl, CancellationToken ct)
    {
        using var connectTimeout = new CancellationTokenSource(ConnectTimeout, clock);
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(
            ct, connectTimeout.Token);
        try
        {
            await socket.ConnectAsync(reconnectUrl, connectCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new EventSubRestartException("reconnect connect timed out");
        }

        string? message = await socket.ReceiveTextAsync(ct)
            ?? throw new EventSubRestartException(
                "reconnect connection closed before session_welcome");

        try
        {
            using JsonDocument document = JsonDocument.Parse(message);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetObjectProperty(root, "metadata", out JsonElement metadata)
                || !TryGetStringProperty(metadata, "message_type", out string? messageType)
                || messageType != "session_welcome")
            {
                throw new EventSubRestartException(
                    "reconnect connection did not start with session_welcome");
            }

            if (!TryGetObjectProperty(root, "payload", out JsonElement payload)
                || !TryReadWelcome(payload, out string sessionId, out TimeSpan? keepalive))
            {
                throw new EventSubRestartException(
                    "reconnect connection sent a malformed session_welcome");
            }

            return (sessionId, keepalive);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException
            or InvalidOperationException)
        {
            throw new EventSubRestartException(
                "reconnect connection sent a malformed session_welcome");
        }
    }

    private static bool TryGetObjectProperty(
        JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object
            && parent.TryGetProperty(name, out value)
            && value.ValueKind == JsonValueKind.Object;
    }

    /// <summary>
    /// The broadcast's start time, which is half of the session id (<see cref="Session.For"/>), so a
    /// substituted value has to be visible. A missing property, a JSON null, an empty string and an
    /// unparsable string all used to arrive here as the same null and be replaced by the clock
    /// without a word, which made a wrong session id impossible to explain after the fact.
    /// </summary>
    private StartedAtRead ReadStartedAt(JsonElement @event, string login)
    {
        if (@event.ValueKind != JsonValueKind.Object
            || !@event.TryGetProperty("started_at", out JsonElement element)
            || element.ValueKind != JsonValueKind.String)
        {
            return Substitute(login, "carried no started_at");
        }

        string text = element.GetString() ?? "";
        if (text.Length == 0)
            return Substitute(login, "carried an empty started_at");

        if (!DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out DateTimeOffset parsed))
        {
            return Substitute(login, "carried an unparsable started_at", text);
        }

        return new StartedAtRead(parsed, Substituted: false);
    }

    /// <summary>
    /// The clock value a missing or unusable started_at falls back to, with the warning that
    /// explains why it was needed.
    /// </summary>
    private StartedAtRead Substitute(string login, string problem, string? value = null)
    {
        if (value is null)
        {
            logger.LogWarning(
                "EventSub stream.online for {Login} {Problem}; its session id will be named from the clock.",
                login,
                problem);
        }
        else
        {
            logger.LogWarning(
                "EventSub stream.online for {Login} {Problem} {StartedAt}; its session id will be named from the clock.",
                login,
                problem,
                value);
        }

        return new StartedAtRead(clock.GetUtcNow(), Substituted: true);
    }

    /// <summary>
    /// A substituted start time is part of the session identity (<see cref="Session.For"/>), so a
    /// reconnect would otherwise name a second session for a broadcast already on disk. The recorded
    /// start keeps the identity stable, which turns the observation into a reopen. A store failure
    /// must not stop the observation, so it keeps the clock value and says so.
    /// </summary>
    private async Task<StartedAtRead> WithRecordedStartAsync(
        StartedAtRead started, string login, string streamId, CancellationToken ct)
    {
        try
        {
            if (await recordedStarts.FindStartedAtAsync(login, streamId, ct) is { } recorded)
            {
                logger.LogInformation(
                    "EventSub stream.online for {Login} had no usable started_at, so {StreamId} keeps the start it was recorded at; the observation reopens that session.",
                    login,
                    streamId);
                return new StartedAtRead(recorded, Substituted: true);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "EventSub could not read the recorded start for {Login} {StreamId}; using the clock.",
                login,
                streamId);
        }

        return started;
    }

    /// <summary>A start time, and whether it was substituted for one that was missing or unusable.</summary>
    private readonly record struct StartedAtRead(DateTimeOffset Value, bool Substituted);

    private static bool TryGetStringProperty(
        JsonElement parent, string name, out string? value)
    {
        value = null;
        if (parent.ValueKind != JsonValueKind.Object
            || !parent.TryGetProperty(name, out JsonElement element)
            || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString();
        return true;
    }

    private static bool TryReadWelcome(
        JsonElement payload, out string sessionId, out TimeSpan? keepalive)
    {
        sessionId = "";
        keepalive = null;
        if (!TryGetObjectProperty(payload, "session", out JsonElement session)
            || !TryGetStringProperty(session, "id", out string? id)
            || string.IsNullOrEmpty(id))
        {
            return false;
        }

        sessionId = id;
        if (session.TryGetProperty("keepalive_timeout_seconds", out JsonElement value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out int seconds)
            && seconds > 0)
        {
            keepalive = TimeSpan.FromSeconds(seconds);
        }

        return true;
    }

    /// <returns>The reconnect URL when Twitch sent <c>session_reconnect</c>; otherwise null.</returns>
    private async Task<Uri?> HandleMessageAsync(
        string message,
        IEventSubSessionBinding session,
        StreamObservationRoute route,
        SessionState state,
        CancellationToken ct)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(message);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Ignoring malformed EventSub message.");
            return null;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetObjectProperty(root, "metadata", out JsonElement metadata)
                || !TryGetStringProperty(metadata, "message_type", out string? messageType)
                || string.IsNullOrEmpty(messageType))
            {
                logger.LogWarning("Ignoring EventSub message without metadata/message_type.");
                return null;
            }

            TryGetStringProperty(metadata, "message_id", out string? messageId);
            if (TryMarkSeen(messageId))
            {
                logger.LogDebug("Ignoring duplicate EventSub message {MessageId}.", messageId);
                return null;
            }

            if (!TryGetObjectProperty(root, "payload", out JsonElement payload))
            {
                logger.LogWarning(
                    "Ignoring EventSub {MessageType} without a payload.", messageType);
                return null;
            }

            switch (messageType)
            {
                case "session_welcome":
                    if (!TryReadWelcome(payload, out string sessionId, out TimeSpan? keepalive))
                    {
                        logger.LogWarning(
                            "Ignoring EventSub session_welcome without a session id.");
                        return null;
                    }

                    state.Keepalive = keepalive ?? DefaultKeepalive;

                    int covered = await session.OnWelcomeAsync(sessionId, ct);
                    state.HadSubscriptions |= covered > 0;
                    return null;

                case "notification":
                    await HandleNotificationAsync(payload, route, ct);
                    return null;

                case "session_keepalive":
                    return null;

                case "session_reconnect":
                    // Push coverage is unchanged: the old socket keeps delivering until the
                    // new one is welcomed, and the binding carries subscriptions over
                    // (WebSocket: they move with the session; conduit: the shard is rebound).
                    string? reconnect = TryGetObjectProperty(
                            payload, "session", out JsonElement reconnectSession)
                        && TryGetStringProperty(
                            reconnectSession, "reconnect_url", out string? reconnectUrl)
                            ? reconnectUrl
                            : null;
                    if (!Uri.TryCreate(reconnect, UriKind.Absolute, out Uri? reconnectUri)
                        || reconnectUri.Scheme != "wss")
                    {
                        logger.LogWarning(
                            "EventSub session_reconnect had an invalid reconnect_url.");
                        throw new EventSubRestartException("invalid reconnect URL");
                    }

                    return reconnectUri;

                case "revocation":
                    session.OnRevocation(payload);
                    return null;
            }

            return null;
        }
    }

    private async Task HandleNotificationAsync(
        JsonElement payload, StreamObservationRoute route, CancellationToken ct)
    {
        string? type = null;
        if (!TryGetObjectProperty(payload, "subscription", out JsonElement subscription)
            || !TryGetStringProperty(subscription, "type", out type)
            || string.IsNullOrEmpty(type))
        {
            logger.LogWarning("Ignoring EventSub notification without a subscription type.");
            return;
        }

        if (type is not ("stream.online" or "stream.offline"))
            return;

        string? userId = null;
        if (!TryGetObjectProperty(payload, "event", out JsonElement @event)
            || !TryGetStringProperty(@event, "broadcaster_user_id", out userId)
            || string.IsNullOrEmpty(userId))
        {
            logger.LogWarning(
                "Ignoring EventSub {Type} notification without a broadcaster user id.", type);
            return;
        }

        ChannelEntry? channel = channels.Snapshot
            .FirstOrDefault(entry => entry.UserId == userId);
        if (channel is null)
            return;

        if (type == "stream.online")
        {
            string? broadcastType = null;
            TryGetStringProperty(@event, "type", out broadcastType);
            if (!string.Equals(broadcastType, "live", StringComparison.Ordinal))
            {
                if (string.IsNullOrEmpty(broadcastType))
                {
                    logger.LogWarning(
                        "EventSub stream.online for {Login} had no broadcast type; treating it as offline.",
                        channel.Login);
                }
                else
                {
                    logger.LogInformation(
                        "EventSub stream.online for {Login} had broadcast type {Type}; treating it as offline.",
                        channel.Login,
                        broadcastType);
                }

                await RouteAsync(route, channel.Login, new StreamObservation.Offline(), ct);
                schedule.Burst(BurstDuration);
                return;
            }

            TryGetStringProperty(@event, "id", out string? streamIdValue);
            string streamId = streamIdValue ?? "";
            if (!TwitchStreamId.IsNumeric(streamId))
            {
                logger.LogWarning(
                    "EventSub stream.online for {Login} had no numeric stream id.", channel.Login);
                return;
            }

            StartedAtRead started = ReadStartedAt(@event, channel.Login);
            if (started.Substituted)
                started = await WithRecordedStartAsync(started, channel.Login, streamId, ct);

            ChannelInfo? info;
            try
            {
                using var lookupTimeout = new CancellationTokenSource(
                    ChannelInfoTimeout, clock);
                using var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(
                    ct, lookupTimeout.Token);
                info = await poller.GetChannelInfoAsync(userId, lookupCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                logger.LogWarning(
                    "EventSub channel lookup timed out for {Login}.", channel.Login);
                info = null;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "EventSub channel lookup failed for {Login}.", channel.Login);
                info = null;
            }

            await RouteAsync(
                route,
                channel.Login,
                new StreamObservation.Live(
                    new LiveStream(
                        streamId,
                        info?.Title ?? "",
                        info?.Game ?? "",
                        started.Value,
                        ThumbnailUrl: null)),
                ct);
        }
        else
        {
            await RouteAsync(route, channel.Login, new StreamObservation.Offline(), ct);
        }

        schedule.Burst(BurstDuration);
    }

    private async Task RouteAsync(
        StreamObservationRoute route,
        string login,
        StreamObservation observation,
        CancellationToken ct)
    {
        try
        {
            await route(login, observation, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "EventSub route failed for {Login}.", login);
        }
    }

    /// <returns>True when the ID was already seen; otherwise records it and returns false.</returns>
    private bool TryMarkSeen(string? messageId)
    {
        if (string.IsNullOrEmpty(messageId))
            return false;

        if (_recentMessageIds.Add(messageId))
        {
            _recentMessageIdsOrder.Enqueue(messageId);
            while (_recentMessageIdsOrder.Count > RecentMessageIdCapacity)
                _recentMessageIds.Remove(_recentMessageIdsOrder.Dequeue());
            return false;
        }

        return true;
    }

    private async Task ObserveAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "EventSub socket operation failed while being observed.");
        }
    }

    /// <summary>
    /// Exponential reconnect backoff: 5 s doubling to 5 minutes, jittered. <see cref="Attempt"/>
    /// counts the delays since the last reset, so the first retry is attempt 1.
    /// </summary>
    private sealed class Backoff(IRetryJitter jitter)
    {
        private TimeSpan _base = InitialBackoff;

        public int Attempt { get; private set; }

        /// <summary>Returns the jittered delay for this attempt and doubles the base for the next.</summary>
        public TimeSpan Next()
        {
            Attempt++;
            TimeSpan delay = jitter.Apply(_base);
            _base = TimeSpan.FromTicks(Math.Min(_base.Ticks * 2, MaxBackoff.Ticks));
            return delay;
        }

        public void Reset()
        {
            _base = InitialBackoff;
            Attempt = 0;
        }
    }

    private sealed class SessionState
    {
        public TimeSpan Keepalive { get; set; } = DefaultKeepalive;
        public bool HadSubscriptions { get; set; }

        /// <summary>Twitch's close code and description when it closed the socket.</summary>
        public string? CloseReason { get; set; }
    }

    /// <summary>
    /// A reconnect socket waiting for its <c>session_welcome</c>, bounded by Twitch's grace period.
    /// It owns the socket until <see cref="TakeSocketAsync"/> hands it over.
    /// </summary>
    private sealed class ReconnectHandoff(
        IEventSubSocket socket,
        Task<(string SessionId, TimeSpan? Keepalive)> welcomed,
        Task deadline,
        CancellationTokenSource cts,
        Func<Task, Task> observe) : IAsyncDisposable
    {
        private IEventSubSocket? _socket = socket;

        public Task<(string SessionId, TimeSpan? Keepalive)> Welcomed { get; } = welcomed;

        public Task Deadline { get; } = deadline;

        public async Task<IEventSubSocket> TakeSocketAsync()
        {
            await cts.CancelAsync();
            await observe(Deadline);
            IEventSubSocket taken = _socket
                ?? throw new InvalidOperationException("The handoff socket was already taken.");
            _socket = null;
            return taken;
        }

        public async ValueTask DisposeAsync()
        {
            await cts.CancelAsync();
            await observe(Welcomed);
            await observe(Deadline);
            if (_socket is not null)
            {
                await _socket.DisposeAsync();
                _socket = null;
            }

            cts.Dispose();
        }
    }
}
