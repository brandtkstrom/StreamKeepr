using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Infrastructure.Media;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// The live index of every Recording session, built off the request path. Each live session has
/// one entry: a single-flight refresh gate, the parsed parts the last build used, the published
/// snapshot, and the refresh backoff. Requests read the published snapshot and never wait;
/// <see cref="LiveIndexRefresher"/> refreshes every live session once per tick.
/// </summary>
/// <remarks>
/// A refresh reads the session record and part playlists without the session lock. A warm
/// refresh only stats part files; only the active last part (or the previous last part once a
/// new part appears) is read again. A failed or timed-out refresh keeps the last-known-good
/// body and backs off. When a session stops being Recording or leaves the library, its whole
/// entry is removed. A build that raced the removal finishes on the orphaned entry and is never
/// served.
/// </remarks>
public sealed class LiveIndex : IAudioOnlyAvailability
{
    private const double MaxBackoffSeconds = 30;

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly RecordingLibrary _library;
    private readonly SessionStore _store;
    private readonly IOptions<StorageOptions> _storage;
    private readonly IPartPlaylistSource _source;
    private readonly TimeProvider _clock;
    private readonly ILogger<LiveIndex> _logger;
    private readonly TimeSpan _refreshInterval;
    private readonly TimeSpan _refreshTimeout;
    private readonly TimeSpan _staleAfter;

    public LiveIndex(
        RecordingLibrary library,
        SessionStore store,
        IOptions<StorageOptions> storage,
        IOptions<LivePlaylistOptions> options,
        TimeProvider clock,
        ILogger<LiveIndex> logger,
        IPartPlaylistSource source)
    {
        ArgumentNullException.ThrowIfNull(options);
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _refreshInterval = TimeSpan.FromSeconds(options.Value.RefreshSeconds);
        _refreshTimeout = TimeSpan.FromSeconds(options.Value.RefreshTimeoutSeconds);
        _staleAfter = TimeSpan.FromSeconds(options.Value.StaleAfterSeconds);
    }

    /// <summary>The interval between refresh ticks.</summary>
    internal TimeSpan RefreshInterval => _refreshInterval;

    /// <summary>Number of sessions with an entry; tests use it to prove entries are evicted.</summary>
    internal int SessionCount => _entries.Count;

    /// <summary>The published snapshot for a session, or null before its first successful refresh.</summary>
    public LiveIndexSnapshot? Find(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return _entries.TryGetValue(id, out Entry? entry) ? entry.Published : null;
    }

    /// <summary>
    /// Decides what the live index endpoint serves for <paramref name="channel"/> and
    /// <paramref name="id"/>, without waiting on a refresh or reading a playlist. The library is
    /// the authority: a Complete session serves its session index even while its live entry still
    /// exists, and a Recording session serves only its published body, however old.
    /// </summary>
    /// <remarks>
    /// The <see cref="PlaylistRendition.AudioOnly"/> rendition is offered only when it exists: a
    /// Complete session with an audio-only index, or a Recording session with a published
    /// audio-only body. Anything else is <see cref="LiveIndexLookup.NotFound"/>, never a wait.
    /// </remarks>
    public LiveIndexLookup Lookup(
        string channel, string id, PlaylistRendition rendition = PlaylistRendition.Media)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(id);

        // Recovery marks the library loaded before the host accepts requests. Before that,
        // nothing may fall back to a disk scan.
        if (!_library.IsLoaded)
            return new LiveIndexLookup.Unavailable("the recording library is not loaded");

        return FindOnChannel(channel, id) is { } summary
            ? Lookup(summary, rendition)
            : new LiveIndexLookup.NotFound();
    }

    /// <inheritdoc/>
    public string? AudioOnlyPlaylistUrl(string channel, string recordingId)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(recordingId);

        return _library.IsLoaded
            && FindOnChannel(channel, recordingId) is { } summary
            && Lookup(summary, PlaylistRendition.AudioOnly) is LiveIndexLookup.SessionIndex or LiveIndexLookup.Live
            ? summary.AudioOnlyPlaylistUrl
            : null;
    }

    private RecordingSummary? FindOnChannel(string channel, string id) =>
        _library.Find(id) is { } summary && string.Equals(summary.Channel, channel, StringComparison.Ordinal)
            ? summary
            : null;

    private LiveIndexLookup Lookup(RecordingSummary summary, PlaylistRendition rendition)
    {
        if (!summary.IsRecording)
        {
            if (!TryResolveScope(summary, out SessionScope? scope))
                return new LiveIndexLookup.NotFound();

            string indexPath = SessionIndexPath(scope.Folder, rendition);
            return File.Exists(indexPath)
                ? new LiveIndexLookup.SessionIndex(indexPath)
                : new LiveIndexLookup.NotFound();
        }

        _entries.TryGetValue(summary.Id, out Entry? entry);
        return rendition switch
        {
            // Media is always offered, so a missing body is a cold cache to retry.
            PlaylistRendition.Media => entry?.Published is { } media
                ? Live(media)
                : new LiveIndexLookup.Unavailable("no live snapshot is cached"),
            // Audio-only is offered only once published; until then it does not exist.
            PlaylistRendition.AudioOnly => entry?.AudioOnlyPublished is { } audio
                ? Live(audio)
                : new LiveIndexLookup.NotFound(),
            _ => throw new ArgumentOutOfRangeException(nameof(rendition), rendition, null),
        };
    }

    private static string SessionIndexPath(string folder, PlaylistRendition rendition) =>
        rendition == PlaylistRendition.AudioOnly
            ? AudioRendition.IndexPath(folder)
            : Path.Combine(folder, SessionStore.IndexFileName);

    /// <summary>The snapshot to publish: <paramref name="current"/> while its body is unchanged.</summary>
    private LiveIndexSnapshot Republish(LiveIndexSnapshot? current, string sessionId, string body) =>
        current is not null && string.Equals(current.Body, body, StringComparison.Ordinal)
            ? current
            : LiveIndexSnapshot.Create(sessionId, body, _clock.GetUtcNow());

    private LiveIndexLookup.Live Live(LiveIndexSnapshot snapshot)
    {
        TimeSpan age = _clock.GetUtcNow() - snapshot.PublishedAt;
        return new LiveIndexLookup.Live(snapshot, age, Stale: age >= _staleAfter);
    }

    /// <summary>
    /// Removes entries for sessions that are no longer recording or no longer in the library,
    /// then refreshes every remaining live session concurrently. Per-session failures never escape.
    /// </summary>
    public async Task RefreshAllAsync(CancellationToken ct)
    {
        if (!_library.IsLoaded)
            return;

        RecordingSummary[] live = _library.All
            .Where(summary => summary.IsRecording)
            .ToArray();
        var liveIds = live.Select(summary => summary.Id).ToHashSet(StringComparer.Ordinal);

        foreach (string id in _entries.Keys)
        {
            if (!liveIds.Contains(id))
                _entries.TryRemove(id, out _);
        }

        await Task.WhenAll(live.Select(summary => RefreshOneAsync(summary, ct)))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Refreshes one live session and returns its current body. Returns immediately with the
    /// published body when the session's gate is busy or its previous failure is still backing
    /// off. Returns the session index instead when the session turns out to be Complete.
    /// </summary>
    public async Task<string?> RefreshOneAsync(RecordingSummary summary, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(summary);

        if (!summary.IsRecording)
        {
            _entries.TryRemove(summary.Id, out _);
            return null;
        }

        Entry entry = _entries.GetOrAdd(summary.Id, static _ => new Entry());
        if (!await entry.Gate.WaitAsync(0, ct).ConfigureAwait(false))
            return entry.Published?.Body;

        try
        {
            DateTimeOffset now = _clock.GetUtcNow();
            if (entry.NextAttemptUtcTicks > now.UtcTicks)
                return entry.Published?.Body;

            using var timeout = new CancellationTokenSource(_refreshTimeout, _clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            try
            {
                SessionRead read = await ReadAsync(summary, entry, linked.Token)
                    .ConfigureAwait(false);
                if (read.Kind != SessionReadKind.Live)
                {
                    Remove(summary.Id, entry);
                    entry.Succeed();
                    return read.Body;
                }

                // Finalize may have completed while this refresh was in flight. The library is
                // the authority: never publish a live body for a session that is no longer
                // Recording; the endpoint already serves the session index.
                if (_library.Find(summary.Id) is not { IsRecording: true })
                {
                    Remove(summary.Id, entry);
                    entry.Succeed();
                    return null;
                }

                string body = read.Body!;
                entry.Published = Republish(entry.Published, summary.Id, body);

                entry.Succeed();
                await RefreshAudioOnlyAsync(summary, entry, read.LiveFolder, ct, linked.Token)
                    .ConfigureAwait(false);
                return body;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                Fail(entry, summary, now, ex, "timed out");
                return entry.Published?.Body;
            }
            catch (Exception ex) when (IsRefreshFailure(ex))
            {
                Fail(entry, summary, now, ex, "failed");
                return entry.Published?.Body;
            }
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>
    /// The thumbnail path: a live recording refreshes through the same single-flight gate and
    /// returns the current body (possibly last-known-good); a Complete recording reads the
    /// session index once and is not cached. The gate is released before this returns.
    /// </summary>
    public async Task<string?> GetOrRefreshAsync(RecordingSummary summary, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(summary);

        if (!summary.IsRecording)
        {
            SessionRead read = await ReadAsync(summary, entry: null, ct).ConfigureAwait(false);
            return read.Kind == SessionReadKind.Complete ? read.Body : null;
        }

        return await RefreshOneAsync(summary, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the session record and folder without the session lock. A Recording session is composed from
    /// its part playlists into <paramref name="entry"/>; without an entry it is not composed.
    /// </summary>
    private async Task<SessionRead> ReadAsync(
        RecordingSummary summary, Entry? entry, CancellationToken ct)
    {
        if (!TryResolveScope(summary, out SessionScope? scope) || !Directory.Exists(scope.Folder))
            return SessionRead.Missing;

        // A record-store failure throws: the refresh fails and the last-known-good body stays
        // live instead of being dropped as a deleted session.
        SessionRecord? record = await _store.TryLoadAsync(scope, ct).ConfigureAwait(false);
        if (record is null)
            return SessionRead.Missing;

        if (record.Status == SessionStatus.Complete)
        {
            string? index = await PartPlaylistReader
                .TryReadAllTextAsync(Path.Combine(scope.Folder, SessionStore.IndexFileName), ct)
                .ConfigureAwait(false);
            return index is null ? SessionRead.Missing : new SessionRead(SessionReadKind.Complete, index);
        }

        if (entry is null)
            return SessionRead.Missing;

        // The gate serializes builds for this entry, so the composition needs no lock.
        LiveComposition built = await LiveIndexComposer
            .BuildAsync(
                entry.Composition,
                PartPlaylistScan.Observe(scope.Folder),
                _store.MinTargetDuration,
                _source,
                ct)
            .ConfigureAwait(false);
        entry.Composition = built;
        return SessionRead.Live(built.Body, scope.Folder);
    }

    /// <summary>
    /// Rebuilds the audio-only body after the media published (ADR-0023). It is best effort: a
    /// failure is logged and keeps the last audio-only body, and never touches the media's
    /// backoff. A body is published only while every media part with segments has its rendition,
    /// so a lagging rendition keeps its last body instead of offering a hole the media lacks. Only
    /// the newest media part may lag: an earlier part without its rendition never gets one, so the
    /// mode is withdrawn rather than left to stall at that part.
    /// </summary>
    private async Task RefreshAudioOnlyAsync(
        RecordingSummary summary,
        Entry entry,
        string folder,
        CancellationToken ct,
        CancellationToken refresh)
    {
        try
        {
            LiveComposition audio = await LiveIndexComposer
                .BuildAsync(
                    entry.AudioOnlyComposition,
                    PartPlaylistScan.Observe(PartFiles.AudioDirectory(folder)),
                    _store.MinTargetDuration,
                    _source,
                    refresh)
                .ConfigureAwait(false);
            entry.AudioOnlyComposition = audio;

            int[] mediaParts = SegmentedParts(entry.Composition!);
            HashSet<int> audioParts = SegmentedParts(audio).ToHashSet();
            if (!AudioRendition.Covers(mediaParts, audioParts))
            {
                // Parts are numbered in recording order, so only the last one is still being written.
                if (!mediaParts.SkipLast(1).All(audioParts.Contains))
                    entry.AudioOnlyPublished = null;
                return;
            }

            entry.AudioOnlyPublished = Republish(entry.AudioOnlyPublished, summary.Id, audio.Body);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException || IsRefreshFailure(ex))
        {
            // Debug, not Warning: this runs every refresh tick, and the outcome is surfaced where it
            // matters, as the mode not being offered and as finalize's Warning when it is final.
            _logger.LogDebug(
                ex,
                "Audio-only live index refresh failed for session {SessionId}; keeping its last body.",
                summary.Id);
        }
    }

    private static int[] SegmentedParts(LiveComposition composition) =>
        composition.Parts
            .Where(part => part.Parsed.HasSegments)
            .Select(part => part.PartNumber)
            .ToArray();

    /// <summary>The scope of the session's folder, refusing ids that would leave the recordings root.</summary>
    private bool TryResolveScope(RecordingSummary summary, [NotNullWhen(true)] out SessionScope? scope) =>
        SessionScope.TryCreate(
            _storage.Value.RecordingsRoot, summary, out scope);

    /// <summary>Removes the entry only if it is still the one this refresh used.</summary>
    private void Remove(string id, Entry entry) =>
        _entries.TryRemove(KeyValuePair.Create(id, entry));

    private void Fail(
        Entry entry,
        RecordingSummary summary,
        DateTimeOffset now,
        Exception exception,
        string outcome)
    {
        (int failures, TimeSpan delay) = entry.Fail(now, _refreshInterval);

        // One Warning per failure window keeps a failing disk visible without flooding the log;
        // later failures in the same window are detail for diagnostics.
        LogLevel level = failures == 1 ? LogLevel.Warning : LogLevel.Debug;
        _logger.Log(
            level,
            exception,
            "Live index refresh {Outcome} for session {SessionId} (failure {FailureCount} in this window); keeping the last-known-good body and retrying in {RetrySeconds:0.#} s.",
            outcome,
            summary.Id,
            failures,
            delay.TotalSeconds);
    }

    private static bool IsRefreshFailure(Exception ex) =>
        ex is IOException
            or UnauthorizedAccessException
            or TimeoutException
            or InvalidDataException
            or NotSupportedException
            or FormatException
            // The session record could not be read; the last-known-good body stays live.
            or System.Data.Common.DbException;

    private enum SessionReadKind
    {
        Live,
        Complete,
        Missing,
    }

    private readonly record struct SessionRead(SessionReadKind Kind, string? Body, string? Folder = null)
    {
        public static SessionRead Missing => new(SessionReadKind.Missing, null);

        /// <summary>A Recording session's composed body; only this kind carries its folder.</summary>
        public static SessionRead Live(string body, string folder) => new(SessionReadKind.Live, body, folder);

        public string LiveFolder => Kind == SessionReadKind.Live && Folder is not null
            ? Folder
            : throw new InvalidOperationException($"A {Kind} session read has no live folder.");
    }

    /// <summary>
    /// One live session. The gate holder alone builds <see cref="Composition"/> and changes the
    /// backoff; <see cref="Published"/> is swapped atomically so a request never sees a partial body.
    /// </summary>
    private sealed class Entry
    {
        private LiveIndexSnapshot? _published;
        private LiveIndexSnapshot? _audioOnlyPublished;
        private int _failures;
        private long _nextAttemptUtcTicks;

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public LiveComposition? Composition { get; set; }

        /// <summary>The audio-only rendition's last build; the gate holder alone sets it.</summary>
        public LiveComposition? AudioOnlyComposition { get; set; }

        public LiveIndexSnapshot? AudioOnlyPublished
        {
            get => Volatile.Read(ref _audioOnlyPublished);
            set => Volatile.Write(ref _audioOnlyPublished, value);
        }

        public LiveIndexSnapshot? Published
        {
            get => Volatile.Read(ref _published);
            set => Volatile.Write(ref _published, value);
        }

        public long NextAttemptUtcTicks => Volatile.Read(ref _nextAttemptUtcTicks);

        public void Succeed()
        {
            Interlocked.Exchange(ref _failures, 0);
            Volatile.Write(ref _nextAttemptUtcTicks, 0);
        }

        public (int Failures, TimeSpan Delay) Fail(DateTimeOffset now, TimeSpan baseDelay)
        {
            int failures = Interlocked.Increment(ref _failures);
            double seconds = baseDelay.TotalSeconds * Math.Pow(2, Math.Min(failures - 1, 5));
            TimeSpan delay = TimeSpan.FromSeconds(Math.Min(seconds, MaxBackoffSeconds));
            Volatile.Write(ref _nextAttemptUtcTicks, now.Add(delay).UtcTicks);
            return (failures, delay);
        }
    }
}
