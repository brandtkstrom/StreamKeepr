using System.Collections.Concurrent;
using StreamKeepr.Infrastructure.Media;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// Per-session cache of the parsed <see cref="ChatTimeline"/>, so a live chat pane polling every
/// half second does not re-read and re-parse every part playlist on each query.
/// </summary>
/// <remarks>
/// Every query stats the part files (cheap) and compares each part's length and last-write time
/// with what the cached snapshot was built from. An unchanged session returns the cached
/// timeline with no playlist read; a changed, new, or replaced part is read again while the
/// others keep their parsed result; a removed part just drops out. A malformed part is left out
/// of the timeline and remembered (it stays malformed until its file changes); a part that cannot
/// be read is left out too but is retried on the next query. Snapshots are immutable and published by reference, so a reader never sees a partial
/// timeline, and concurrent cold queries for one session share a single build. The cache holds at
/// most <c>maxEntries</c> sessions (least recently used goes first), and drops a session that left
/// the library or finished recording after it was last read as recording.
///
/// The "part unchanged" rule (length and last-write time) mirrors <see cref="LiveIndexComposer"/>;
/// change both together.
/// </remarks>
public sealed class ChatTimelineCache : IDisposable
{
    public const int DefaultMaxEntries = 64;

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly IPartPlaylistSource _source;
    private readonly RecordingLibrary _library;
    private readonly ILogger<ChatTimelineCache> _logger;
    private readonly int _maxEntries;
    private long _accessClock;

    public ChatTimelineCache(
        IPartPlaylistSource source,
        RecordingLibrary library,
        ILogger<ChatTimelineCache> logger,
        int maxEntries = DefaultMaxEntries)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _maxEntries = maxEntries;
        _library.Changed += Sweep;
    }

    /// <summary>Number of cached sessions; tests use it to prove eviction and the bound.</summary>
    internal int EntryCount => _entries.Count;

    public void Dispose() => _library.Changed -= Sweep;

    /// <summary>
    /// The timeline of <paramref name="directory"/>'s part playlists. <paramref name="isRecording"/>
    /// marks the entry so it is dropped once the session stops recording.
    /// </summary>
    public async Task<ChatTimeline> GetAsync(
        string sessionId,
        string directory,
        double leadInSeconds,
        bool isRecording,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        if (!Directory.Exists(directory))
        {
            _entries.TryRemove(sessionId, out _);
            return ChatTimeline.Empty(leadInSeconds);
        }

        PartStat[] observed;
        try
        {
            observed = Observe(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not list parts in {Directory}; chat cannot be placed.", directory);
            return ChatTimeline.Empty(leadInSeconds);
        }

        Entry entry = _entries.GetOrAdd(sessionId, _ => new Entry());
        entry.Touch(Interlocked.Increment(ref _accessClock), isRecording);
        TrimToBound(sessionId);

        if (entry.Snapshot is { } warm && warm.IsCurrent(directory, observed))
            return entry.Publish(warm.WithLeadIn(leadInSeconds)).Timeline;

        await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Snapshot? previous = entry.Snapshot;
            if (previous is not null && previous.IsCurrent(directory, observed))
                return entry.Publish(previous.WithLeadIn(leadInSeconds)).Timeline;

            Snapshot built = await BuildAsync(directory, observed, previous, leadInSeconds, ct)
                .ConfigureAwait(false);
            entry.Snapshot = built;
            return built.Timeline;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>
    /// The parsed part timings of <paramref name="directory"/>, reusing the same stat-validated
    /// cache as <see cref="GetAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<TimelinePart>> GetPartsAsync(
        string sessionId,
        string directory,
        bool isRecording,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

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
            return ToTimelineParts(warm.Parts);

        await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Snapshot? previous = entry.Snapshot;
            if (previous is not null && previous.IsCurrent(directory, observed))
                return ToTimelineParts(previous.Parts);

            double leadIn = previous?.Timeline.LeadInSeconds ?? 0;
            Snapshot built = await BuildAsync(directory, observed, previous, leadIn, ct)
                .ConfigureAwait(false);
            entry.Snapshot = built;
            return ToTimelineParts(built.Parts);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private static TimelinePart[] ToTimelineParts(IReadOnlyList<CachedPart> parts) =>
        parts.Select(part => part.Parsed)
            .OfType<TimelinePart>()
            .ToArray();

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

    private async Task<Snapshot> BuildAsync(
        string directory,
        PartStat[] observed,
        Snapshot? previous,
        double leadInSeconds,
        CancellationToken ct)
    {
        var parsed = new List<CachedPart>(observed.Length);
        bool hasFailures = false;
        foreach (PartStat stat in observed)
        {
            if (previous?.Reusable(stat) is { } reused)
            {
                parsed.Add(reused);
                continue;
            }

            ParseOutcome outcome = await TryParseAsync(stat, ct).ConfigureAwait(false);
            if (outcome.Unreadable)
                hasFailures = true;
            else
                parsed.Add(new CachedPart(stat, outcome.Part));
        }

        return new Snapshot(
            directory, observed, parsed, hasFailures,
            ChatTimeline.Create(Placed(parsed), leadInSeconds));
    }

    private static IEnumerable<TimelinePart> Placed(IEnumerable<CachedPart> parts) =>
        parts.Select(part => part.Parsed).OfType<TimelinePart>();

    private async Task<ParseOutcome> TryParseAsync(PartStat stat, CancellationToken ct)
    {
        string text;
        try
        {
            text = await _source.ReadAsync(stat.Path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Part playlist {Path} could not be read; its chat is not placed.", stat.Path);
            return ParseOutcome.Unreadable_;
        }

        try
        {
            PlaylistTimeline timeline = PlaylistTimeline.Parse(text);
            return new ParseOutcome(
                false, new TimelinePart(stat.Part, timeline.FirstProgramDateTime, timeline.Duration));
        }
        catch (FormatException ex)
        {
            _logger.LogWarning(ex, "Part playlist {Path} is malformed; its chat is not placed.", stat.Path);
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
        public static ParseOutcome Unreadable_ { get; } = new(true, null);
    }

    /// <summary>A part seen at <see cref="Stat"/>; <see cref="Parsed"/> is null when it was malformed.</summary>
    private sealed record CachedPart(PartStat Stat, TimelinePart? Parsed);

    /// <summary>An immutable timeline plus the file observations it was built from.</summary>
    private sealed record Snapshot(
        string Directory,
        PartStat[] Observed,
        IReadOnlyList<CachedPart> Parts,
        bool HasFailures,
        ChatTimeline Timeline)
    {
        /// <summary>True when nothing changed and no part is waiting for a retry.</summary>
        public bool IsCurrent(string directory, PartStat[] now) =>
            !HasFailures &&
            string.Equals(Directory, directory, StringComparison.Ordinal) &&
            Observed.Length == now.Length &&
            Observed.Zip(now).All(pair => pair.First.SameFile(pair.Second));

        public CachedPart? Reusable(PartStat stat) =>
            Parts.FirstOrDefault(part => part.Stat.SameFile(stat));

        /// <summary>The same parts at another lead-in; no file is read.</summary>
        public Snapshot WithLeadIn(double leadInSeconds) =>
            Timeline.LeadInSeconds == leadInSeconds
                ? this
                : this with
                {
                    Timeline = ChatTimeline.Create(Placed(Parts), leadInSeconds),
                };
    }

    private sealed class Entry
    {
        private Snapshot? _snapshot;
        private long _lastAccess;
        private volatile bool _lastReadWhileRecording;

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public Snapshot? Snapshot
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

        /// <summary>
        /// Stores a snapshot re-derived for another lead-in. It was derived from a current one, and
        /// every query revalidates against the files, so a racing overwrite is harmless.
        /// </summary>
        public Snapshot Publish(Snapshot snapshot)
        {
            if (!ReferenceEquals(Snapshot, snapshot))
                Snapshot = snapshot;

            return snapshot;
        }
    }
}
