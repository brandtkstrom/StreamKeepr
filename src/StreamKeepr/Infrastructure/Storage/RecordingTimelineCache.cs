using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Infrastructure.Media;
using StreamKeepr.Infrastructure.Records;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// Outcome of <see cref="RecordingTimelineCache.GetAsync"/>. <see cref="IsPathValid"/> is false
/// only when the summary's channel or session id cannot form a safe path; in that case
/// <see cref="Timeline"/> is empty and carries the configured fallback lead-in. Missing directories
/// and transient directory-read failures keep <see cref="IsPathValid"/> true with an empty timeline.
/// </summary>
public readonly record struct RecordingTimelineResult(RecordingTimeline Timeline, bool IsPathValid);

/// <summary>
/// Assembles a session's <see cref="RecordingTimeline"/> behind one seam, caching parsed part
/// playlists per session so live timeline and chat-replay polling never re-reads unchanged files.
/// </summary>
/// <remarks>
/// Every query stats the part files (cheap) and compares each part's length and last-write time
/// with the cached snapshot. An unchanged session reuses its parsed <see cref="TimelinePart"/>
/// array with no playlist read; a changed, new, or replaced part is read again while the others
/// keep their parsed result; a removed part drops out. A malformed part is left out and remembered
/// until its file changes; an unreadable part is left out and retried on the next query. Snapshots
/// are immutable and published by reference, concurrent cold queries for one session share a single
/// build, the cache holds at most <c>maxEntries</c> sessions (least recently used evicted first),
/// and <see cref="Sweep"/> drops sessions that left the library or finished recording after being
/// read while recording.
///
/// The session's chat lead-in (<c>ChatSessions.LeadInSeconds</c>, falling back to
/// <see cref="ChatOptions.LeadInSeconds"/>) and captured ad breaks are read fresh per query in one
/// short-lived record-store context so they never go stale without write-path invalidation. An
/// unsafe channel or session id returns <see cref="RecordingTimelineResult.IsPathValid"/> false
/// with an empty timeline without touching disk, cache, or store.
///
/// The "part unchanged" rule (length and last-write time) mirrors <see cref="LiveIndexComposer"/>;
/// change both together.
/// </remarks>
public sealed class RecordingTimelineCache : IDisposable
{
    public const int DefaultMaxEntries = 64;

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly IPartPlaylistSource _source;
    private readonly RecordingLibrary _library;
    private readonly IDbContextFactory<RecordStoreDbContext> _contexts;
    private readonly IOptions<StorageOptions> _storage;
    private readonly IOptions<ChatOptions> _chatOptions;
    private readonly ILogger<RecordingTimelineCache> _logger;
    private readonly int _maxEntries;
    private long _accessClock;

    public RecordingTimelineCache(
        IPartPlaylistSource source,
        RecordingLibrary library,
        IDbContextFactory<RecordStoreDbContext> contexts,
        IOptions<StorageOptions> storage,
        IOptions<ChatOptions> chatOptions,
        ILogger<RecordingTimelineCache> logger,
        int maxEntries = DefaultMaxEntries)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _chatOptions = chatOptions ?? throw new ArgumentNullException(nameof(chatOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _maxEntries = maxEntries;
        _library.Changed += Sweep;
    }

    /// <summary>Number of cached sessions; tests use it to prove eviction and the bound.</summary>
    internal int EntryCount => _entries.Count;

    public void Dispose() => _library.Changed -= Sweep;

    /// <summary>
    /// Builds the <see cref="RecordingTimeline"/> for <paramref name="summary"/> using cached part
    /// timings and fresh lead-in and ad-break rows. <see cref="RecordingSummary.IsRecording"/>
    /// marks the cache entry so it is dropped once the session stops recording.
    /// </summary>
    public async Task<RecordingTimelineResult> GetAsync(RecordingSummary summary, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(summary);

        if (ChatLogStore.TrySessionDirectory(_storage.Value.RecordingsRoot, summary) is not { } directory)
        {
            return new RecordingTimelineResult(
                RecordingTimeline.Empty(summary.StartedAt, _chatOptions.Value.LeadInSeconds),
                IsPathValid: false);
        }

        TimelinePart[] parts = await GetPartsAsync(summary.Id, directory, summary.IsRecording, ct)
            .ConfigureAwait(false);

        (int leadIn, IReadOnlyList<AdBreak> adBreaks) = await ReadSessionTimingAsync(
                summary.Id, readAdBreaks: parts.Length > 0, ct)
            .ConfigureAwait(false);

        RecordingTimeline timeline = parts.Length == 0
            ? RecordingTimeline.Empty(summary.StartedAt, leadIn)
            : RecordingTimeline.Create(summary.StartedAt, leadIn, parts, adBreaks);
        return new RecordingTimelineResult(timeline, IsPathValid: true);
    }

    /// <summary>
    /// Drops sessions that left the library, and sessions last read while recording that have
    /// finished. A finished session that was only ever read once complete keeps its entry.
    /// </summary>
    public void Sweep()
    {
        foreach ((string sessionId, Entry entry) in _entries)
        {
            RecordingSummary? summary = _library.Find(sessionId);
            if (summary is null || (entry.LastReadWhileRecording && !summary.IsRecording))
                _entries.TryRemove(sessionId, out _);
        }
    }

    private async Task<TimelinePart[]> GetPartsAsync(
        string sessionId,
        string directory,
        bool isRecording,
        CancellationToken ct)
    {
        if (!Directory.Exists(directory))
        {
            _entries.TryRemove(sessionId, out _);
            return [];
        }

        PartStat[] observed;
        try
        {
            observed = Observe(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not list parts in {Directory}; timeline cannot be built.", directory);
            return [];
        }

        Entry entry = _entries.GetOrAdd(sessionId, _ => new Entry());
        entry.Touch(Interlocked.Increment(ref _accessClock), isRecording);
        TrimToBound(sessionId);

        if (entry.Snapshot is { } warm && warm.IsCurrent(directory, observed))
            return warm.Placed;

        await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            PartSnapshot? previous = entry.Snapshot;
            if (previous is not null && previous.IsCurrent(directory, observed))
                return previous.Placed;

            PartSnapshot built = await BuildAsync(directory, observed, previous, ct)
                .ConfigureAwait(false);
            entry.Snapshot = built;
            return built.Placed;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private async Task<(int LeadInSeconds, IReadOnlyList<AdBreak> AdBreaks)> ReadSessionTimingAsync(
        string sessionId, bool readAdBreaks, CancellationToken ct)
    {
        await using RecordStoreDbContext db = await _contexts.CreateDbContextAsync(ct)
            .ConfigureAwait(false);
        int? storedLeadIn = await db.ChatSessions.AsNoTracking()
            .Where(row => row.SessionId == sessionId)
            .Select(row => (int?)row.LeadInSeconds)
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);
        int leadIn = storedLeadIn ?? _chatOptions.Value.LeadInSeconds;
        IReadOnlyList<AdBreak> adBreaks = readAdBreaks
            ? await AdBreaks.ReadAsync(db, sessionId, ct).ConfigureAwait(false)
            : [];
        return (leadIn, adBreaks);
    }

    private static PartStat[] Observe(string directory)
    {
        var stats = new List<PartStat>();
        foreach (FileInfo file in new DirectoryInfo(directory).EnumerateFiles(PartFiles.PlaylistGlob))
        {
            if (PartFiles.TryParsePlaylist(file.Name, out int part) && PartFiles.IsValidPart(part))
                stats.Add(new PartStat(part, file.FullName, file.Length, file.LastWriteTimeUtc));
        }

        stats.Sort((left, right) => left.Part.CompareTo(right.Part));
        return [.. stats];
    }

    private async Task<PartSnapshot> BuildAsync(
        string directory,
        PartStat[] observed,
        PartSnapshot? previous,
        CancellationToken ct)
    {
        var parsed = new List<CachedPart>(observed.Length);
        var placed = new List<TimelinePart>(observed.Length);
        bool hasFailures = false;
        foreach (PartStat stat in observed)
        {
            if (previous?.Reusable(stat) is { } reused)
            {
                parsed.Add(reused);
                if (reused.Parsed is { } reusedPart)
                    placed.Add(reusedPart);
                continue;
            }

            ParseOutcome outcome = await TryParseAsync(stat, ct).ConfigureAwait(false);
            if (outcome.Unreadable)
            {
                hasFailures = true;
            }
            else
            {
                parsed.Add(new CachedPart(stat, outcome.Part));
                if (outcome.Part is { } part)
                    placed.Add(part);
            }
        }

        return new PartSnapshot(directory, observed, parsed, [.. placed], hasFailures);
    }

    private async Task<ParseOutcome> TryParseAsync(PartStat stat, CancellationToken ct)
    {
        string text;
        try
        {
            text = await _source.ReadAsync(stat.Path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Part playlist {Path} could not be read; omitted from timeline.", stat.Path);
            return ParseOutcome.Retry;
        }

        try
        {
            PlaylistTimeline timeline = PlaylistTimeline.Parse(text);
            return new ParseOutcome(
                false, new TimelinePart(stat.Part, timeline.FirstProgramDateTime, timeline.Duration));
        }
        catch (FormatException ex)
        {
            _logger.LogWarning(ex, "Part playlist {Path} is malformed; omitted from timeline.", stat.Path);
            return new ParseOutcome(false, null);
        }
    }

    /// <summary>Evicts least recently used sessions, never <paramref name="keep"/>, until within the bound.</summary>
    private void TrimToBound(string keep)
    {
        while (_entries.Count > _maxEntries)
        {
            string? oldestKey = null;
            long oldestAccess = long.MaxValue;
            foreach ((string key, Entry entry) in _entries)
            {
                if (key != keep && entry.LastAccess < oldestAccess)
                {
                    oldestKey = key;
                    oldestAccess = entry.LastAccess;
                }
            }

            if (oldestKey is null || !_entries.TryRemove(oldestKey, out _))
                return;
        }
    }

    private readonly record struct PartStat(int Part, string Path, long Length, DateTime LastWriteUtc)
    {
        public bool SameFile(PartStat other) =>
            Part == other.Part && Length == other.Length && LastWriteUtc == other.LastWriteUtc;
    }

    /// <summary>A part's parse result: unreadable (retry), or readable with timing, or malformed (null).</summary>
    private readonly record struct ParseOutcome(bool Unreadable, TimelinePart? Part)
    {
        public static ParseOutcome Retry { get; } = new(true, null);
    }

    /// <summary>A part seen at <see cref="Stat"/>; <see cref="Parsed"/> is null when it was malformed.</summary>
    private sealed record CachedPart(PartStat Stat, TimelinePart? Parsed);

    /// <summary>Immutable parsed part timings plus the file observations they were built from.</summary>
    private sealed record PartSnapshot(
        string Directory,
        PartStat[] Observed,
        IReadOnlyList<CachedPart> Parts,
        TimelinePart[] Placed,
        bool HasFailures)
    {
        /// <summary>True when nothing changed and no part is waiting for a retry.</summary>
        public bool IsCurrent(string directory, PartStat[] now)
        {
            if (HasFailures ||
                Observed.Length != now.Length ||
                !string.Equals(Directory, directory, StringComparison.Ordinal))
            {
                return false;
            }

            for (int i = 0; i < Observed.Length; i++)
            {
                if (!Observed[i].SameFile(now[i]))
                    return false;
            }

            return true;
        }

        public CachedPart? Reusable(PartStat stat) =>
            Parts.FirstOrDefault(part => part.Stat.SameFile(stat));
    }

    private sealed class Entry
    {
        private PartSnapshot? _snapshot;
        private long _lastAccess;
        private volatile bool _lastReadWhileRecording;

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public PartSnapshot? Snapshot
        {
            get => Volatile.Read(ref _snapshot);
            set => Volatile.Write(ref _snapshot, value);
        }

        public long LastAccess => Interlocked.Read(ref _lastAccess);

        public bool LastReadWhileRecording => _lastReadWhileRecording;

        public void Touch(long tick, bool isRecording)
        {
            Interlocked.Exchange(ref _lastAccess, tick);
            _lastReadWhileRecording = isRecording;
        }
    }
}
