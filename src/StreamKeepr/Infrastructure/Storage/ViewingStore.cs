using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using StreamKeepr.Infrastructure.Records;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// Body of <c>PUT /api/recordings/{id}/progress</c>. <paramref name="Viewer"/> is the viewer the
/// page was opened as; it is only compared with the request's own sign-in, never trusted.
/// </summary>
public sealed record ProgressRequest(
    [property: JsonRequired] double PositionSec,
    [property: JsonRequired] string Viewer);

/// <summary>
/// Viewing state: each viewer's resume positions and seen recordings (ADR-0025). Every read and
/// write names the viewer.
/// </summary>
public interface IViewingStore
{
    event Action? Changed;

    double? ResumePosition(Viewer viewer, string recordingId);

    bool IsSeen(Viewer viewer, string recordingId);

    /// <summary>
    /// Saves where the viewer is. Within 30 s of a complete recording's end there is nothing left
    /// to resume, so the recording becomes seen instead.
    /// </summary>
    Task SavePositionAsync(Viewer viewer, string recordingId, double positionSec);

    /// <summary>Back at the live edge, or replaying from the start. Never marks a recording seen.</summary>
    Task ClearPositionAsync(Viewer viewer, string recordingId);

    /// <summary>
    /// Playback reached the end at <paramref name="positionSec"/>. The recording becomes seen; an
    /// open session keeps the position instead, and the 30 s rule decides once it finishes.
    /// </summary>
    Task ReachedEndAsync(Viewer viewer, string recordingId, double positionSec);

    /// <summary>Marked by hand. Seen drops the resume position; unseen leaves any position alone.</summary>
    Task SetSeenAsync(Viewer viewer, string recordingId, bool seen);

    /// <summary>Drops every viewer's state for a deleted recording.</summary>
    Task ForgetAsync(string recordingId);

    /// <summary>
    /// Gives the resume positions that predate per-person state to <paramref name="viewer"/>, if
    /// this is the first signed-in person to ask. Later calls do nothing.
    /// </summary>
    Task ClaimAsync(Viewer viewer);
}

/// <summary>
/// The only writer of the record store's viewing-state tables (ADR-0014, ADR-0025), read from an
/// in-memory projection loaded at startup. Every change updates the projection, raises
/// <see cref="Changed"/>, then writes the entry through; writes run one at a time in the order the
/// changes were made. A failed write is logged and the projection keeps the change, so a broken
/// database never blocks playback; the rows catch up on the next successful write for that entry.
/// A complete session that is reopened becomes unseen for everyone. Deleting a session record
/// cascades its rows. Viewer keys and what they watched are personal data and are never logged.
/// </summary>
public sealed class ViewingStore : IViewingStore, IHostedService, IDisposable
{
    public const double EndMargin = 30;

    private readonly RecordingLibrary _library;
    private readonly IDbContextFactory<RecordStoreDbContext> _records;
    private readonly RecordStoreState _recordStore;
    private readonly TimeProvider _clock;
    private readonly ILogger<ViewingStore> _logger;
    private readonly object _gate = new();
    private readonly Dictionary<Entry, Position> _positions = [];
    private readonly Dictionary<Entry, DateTimeOffset> _seen = [];

    /// <summary>Positions from before per-person state, until the first signed-in person takes them.</summary>
    private readonly Dictionary<string, Position> _unclaimed = new(StringComparer.Ordinal);

    /// <summary>Sessions last known to be complete, so a reopening can be told from a new session.</summary>
    private readonly HashSet<string> _complete = new(StringComparer.Ordinal);

    /// <summary>
    /// The last queued write. A store failure never faults it; any other failure faults only that
    /// write's own task, after it is logged. Guarded by <see cref="_gate"/>.
    /// </summary>
    private Task _writes = Task.CompletedTask;

    /// <summary>A claim made in memory but not yet stored. Touched only by the serialized writes.</summary>
    private string? _unstoredClaim;

    public ViewingStore(
        RecordingLibrary library,
        IDbContextFactory<RecordStoreDbContext> records,
        RecordStoreState recordStore,
        TimeProvider clock,
        ILogger<ViewingStore> logger)
    {
        _library = library;
        _records = records;
        _recordStore = recordStore;
        _clock = clock;
        _logger = logger;
        _library.Changed += OnLibraryChanged;
    }

    public event Action? Changed;

    public double? ResumePosition(Viewer viewer, string recordingId)
    {
        Entry entry = EntryOf(viewer, recordingId);
        lock (_gate)
            return _positions.TryGetValue(entry, out Position position) ? position.Seconds : null;
    }

    public bool IsSeen(Viewer viewer, string recordingId)
    {
        Entry entry = EntryOf(viewer, recordingId);
        lock (_gate)
            return _seen.ContainsKey(entry);
    }

    public Task SavePositionAsync(Viewer viewer, string recordingId, double positionSec)
    {
        Entry entry = EntryOf(viewer, recordingId);
        if (!double.IsFinite(positionSec) || _library.Find(recordingId) is not { } summary)
            return Task.CompletedTask;

        // An open session keeps any position the viewer left behind the live edge. The live edge
        // sits inside the end margin, and the library's duration trails the player's, so neither
        // the margin nor the upper clamp applies until the capture finishes.
        if (summary.IsRecording)
            return Apply(entry, () => PlaceLocked(entry, Math.Max(0, positionSec)));

        if (summary.DurationSeconds is not double duration || !double.IsFinite(duration))
            return Task.CompletedTask;

        double position = Math.Clamp(positionSec, 0, Math.Max(0, duration));
        return Apply(entry, () => IsNearEnd(position, duration)
            ? MarkSeenLocked(entry)
            : PlaceLocked(entry, position));
    }

    public Task ClearPositionAsync(Viewer viewer, string recordingId)
    {
        Entry entry = EntryOf(viewer, recordingId);
        return Apply(entry, () => _positions.Remove(entry));
    }

    public Task ReachedEndAsync(Viewer viewer, string recordingId, double positionSec)
    {
        Entry entry = EntryOf(viewer, recordingId);
        if (_library.Find(recordingId) is not { } summary)
            return Task.CompletedTask;

        // The player can see the playlist end before the library hears the session finished. The
        // kept position lets OnLibraryChanged mark it seen then, unless the session carries on.
        return summary.IsRecording
            ? SavePositionAsync(viewer, recordingId, positionSec)
            : Apply(entry, () => MarkSeenLocked(entry));
    }

    public Task SetSeenAsync(Viewer viewer, string recordingId, bool seen)
    {
        Entry entry = EntryOf(viewer, recordingId);
        if (_library.Find(recordingId) is null)
            return Task.CompletedTask;
        return Apply(entry, () => seen ? MarkSeenLocked(entry) : _seen.Remove(entry));
    }

    public Task ForgetAsync(string recordingId)
    {
        ArgumentNullException.ThrowIfNull(recordingId);
        Task write;
        bool changed;
        lock (_gate)
        {
            changed = ForgetLocked(recordingId);
            write = EnqueueLocked(async db =>
            {
                await db.ResumePositions.Where(row => row.SessionId == recordingId).ExecuteDeleteAsync();
                await db.SeenRecordings.Where(row => row.SessionId == recordingId).ExecuteDeleteAsync();
                await db.UnclaimedResumePositions.Where(row => row.SessionId == recordingId).ExecuteDeleteAsync();
            });
        }

        if (changed)
            Changed?.Invoke();
        return write;
    }

    public Task ClaimAsync(Viewer viewer)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        if (!viewer.IsPerson)
            return Task.CompletedTask;

        Task write;
        lock (_gate)
        {
            if (_unclaimed.Count == 0)
                return Task.CompletedTask;

            foreach ((string recordingId, Position position) in _unclaimed)
                _positions.TryAdd(new Entry(viewer.Key, recordingId), position);
            _unclaimed.Clear();

            string key = viewer.Key;
            write = EnqueueLocked(_ => Task.CompletedTask, claimant: key);
            // A copy left near the end of a capture that has finished since is a seen recording.
            SettleLocked();
        }

        Changed?.Invoke();
        return write;
    }

    /// <summary>
    /// Loads the stored state once at startup. A position that is negative or not finite is
    /// skipped. An unreadable store logs and starts empty: viewing state never stops startup.
    /// </summary>
    public async Task LoadAsync(CancellationToken ct)
    {
        _recordStore.EnsurePrepared();

        List<ResumePositionRow> positions = [];
        List<SeenRecordingRow> seen = [];
        List<UnclaimedResumePositionRow> unclaimed = [];
        try
        {
            await using RecordStoreDbContext db = await _records.CreateDbContextAsync(ct);
            positions = await db.ResumePositions.AsNoTracking().ToListAsync(ct);
            seen = await db.SeenRecordings.AsNoTracking().ToListAsync(ct);
            unclaimed = await db.UnclaimedResumePositions.AsNoTracking().ToListAsync(ct);
        }
        catch (Exception ex) when (RecordStoreFailures.IsStoreFailure(ex))
        {
            _logger.LogWarning(ex, "Could not read the stored viewing state; starting empty.");
            (positions, seen, unclaimed) = ([], [], []);
        }

        lock (_gate)
        {
            _positions.Clear();
            _seen.Clear();
            _unclaimed.Clear();
            foreach (ResumePositionRow row in positions)
            {
                if (IsValid(row.PositionSeconds))
                    _positions[new Entry(row.ViewerKey, row.SessionId)] = new Position(row.PositionSeconds, row.UpdatedAt);
            }

            foreach (SeenRecordingRow row in seen)
                _seen[new Entry(row.ViewerKey, row.SessionId)] = row.SeenAt;

            foreach (UnclaimedResumePositionRow row in unclaimed)
            {
                if (IsValid(row.PositionSeconds))
                    _unclaimed[row.SessionId] = new Position(row.PositionSeconds, row.UpdatedAt);
            }
        }

        // The library may have finished loading first; settle what it already knows.
        OnLibraryChanged();
    }

    /// <summary>
    /// Completes once every write queued so far has finished. A write that faulted already
    /// faulted its caller and was logged, so flushing (and shutdown) does not rethrow it.
    /// </summary>
    public async Task FlushAsync(CancellationToken ct)
    {
        Task writes;
        lock (_gate)
            writes = _writes;
        await writes.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        ct.ThrowIfCancellationRequested();
    }

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => LoadAsync(cancellationToken);

    // Writes are already through; shutdown only waits for one still in flight.
    Task IHostedService.StopAsync(CancellationToken cancellationToken) => FlushAsync(cancellationToken);

    public void Dispose() => _library.Changed -= OnLibraryChanged;

    private static Entry EntryOf(Viewer viewer, string recordingId)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        ArgumentNullException.ThrowIfNull(recordingId);
        return new Entry(viewer.Key, recordingId);
    }

    private static bool IsValid(double seconds) => double.IsFinite(seconds) && seconds >= 0;

    /// <summary>
    /// The 30 s rule. A position of 0 is a recording that was opened and not played, which must
    /// not count as its end even when the whole recording is shorter than the margin.
    /// </summary>
    private static bool IsNearEnd(double position, double duration) =>
        position > 0 && position >= duration - EndMargin;

    /// <summary>Runs one change to one entry and, when it changed something, writes the entry through.</summary>
    private Task Apply(Entry entry, Func<bool> change)
    {
        if (entry.ViewerKey == Viewer.Unknown.Key)
            return Task.CompletedTask;

        Task write;
        lock (_gate)
        {
            if (!change())
                return Task.CompletedTask;
            write = EnqueueEntryLocked(entry);
        }

        Changed?.Invoke();
        return write;
    }

    private bool PlaceLocked(Entry entry, double seconds)
    {
        if (_positions.TryGetValue(entry, out Position existing) && existing.Seconds == seconds)
            return false;
        _positions[entry] = new Position(seconds, _clock.GetUtcNow());
        return true;
    }

    private bool MarkSeenLocked(Entry entry)
    {
        bool dropped = _positions.Remove(entry);
        return _seen.TryAdd(entry, _clock.GetUtcNow()) || dropped;
    }

    private bool ForgetLocked(string recordingId)
    {
        bool changed = false;
        foreach (Entry entry in _positions.Keys.Concat(_seen.Keys).Where(entry => entry.RecordingId == recordingId).ToArray())
            changed |= _positions.Remove(entry) | _seen.Remove(entry);
        _unclaimed.Remove(recordingId);
        _complete.Remove(recordingId);
        return changed;
    }

    /// <summary>Queues the entry's current state. Callers hold <see cref="_gate"/>.</summary>
    private Task EnqueueEntryLocked(Entry entry)
    {
        Position? position = _positions.TryGetValue(entry, out Position held) ? held : null;
        DateTimeOffset? seenAt = _seen.TryGetValue(entry, out DateTimeOffset at) ? at : null;
        return EnqueueLocked(db => StoreEntryAsync(db, entry, position, seenAt));
    }

    /// <summary>Queues one write behind every earlier one. Callers hold <see cref="_gate"/>.</summary>
    private Task EnqueueLocked(Func<RecordStoreDbContext, Task> write, string? claimant = null)
    {
        _writes = WriteAfterAsync(_writes, write, claimant);
        return _writes;
    }

    private async Task WriteAfterAsync(Task previous, Func<RecordStoreDbContext, Task> write, string? claimant)
    {
        // A write that failed for any other reason already faulted its own caller; it must not
        // stop the writes queued behind it.
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _unstoredClaim ??= claimant;
        try
        {
            await using RecordStoreDbContext db = await _records.CreateDbContextAsync(CancellationToken.None);
            await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
            // A claim that could not be stored is retried ahead of the next write, so what the
            // person has saved since is never overwritten by the older copy.
            if (_unstoredClaim is { } key)
                await StoreClaimAsync(db, key);
            await write(db);
            await transaction.CommitAsync(CancellationToken.None);
            _unstoredClaim = null;
        }
        catch (Exception ex) when (RecordStoreFailures.IsStoreFailure(ex))
        {
            // Viewing state is best effort: playback and recording carry on regardless (ADR-0014).
            _logger.LogWarning(ex, "Could not save viewing state; it is kept in memory.");
        }
        catch (Exception ex)
        {
            // Not a store failure, so a bug: log it here, where it happened, because a write
            // queued by a library change has no caller to observe it.
            _logger.LogError(ex, "Writing viewing state failed unexpectedly.");
            throw;
        }
    }

    private static async Task StoreClaimAsync(RecordStoreDbContext db, string viewerKey)
    {
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO "ResumePositions" ("ViewerKey", "SessionId", "PositionSeconds", "UpdatedAt")
             SELECT {viewerKey}, "SessionId", "PositionSeconds", "UpdatedAt" FROM "UnclaimedResumePositions"
             WHERE true
             ON CONFLICT DO NOTHING
             """);
        await db.UnclaimedResumePositions.ExecuteDeleteAsync();
    }

    /// <summary>
    /// Makes one entry's rows match its state. Only this store writes the tables and its writes
    /// are serialized, so an insert cannot race another one. A session without a record fails its
    /// foreign key.
    /// </summary>
    private static async Task StoreEntryAsync(
        RecordStoreDbContext db, Entry entry, Position? position, DateTimeOffset? seenAt)
    {
        IQueryable<ResumePositionRow> positionRow = db.ResumePositions
            .Where(row => row.ViewerKey == entry.ViewerKey && row.SessionId == entry.RecordingId);
        if (position is not { } held)
        {
            await positionRow.ExecuteDeleteAsync();
        }
        else if (await positionRow.ExecuteUpdateAsync(set => set
            .SetProperty(row => row.PositionSeconds, held.Seconds)
            .SetProperty(row => row.UpdatedAt, held.At)) == 0)
        {
            db.ResumePositions.Add(new ResumePositionRow
            {
                ViewerKey = entry.ViewerKey,
                SessionId = entry.RecordingId,
                PositionSeconds = held.Seconds,
                UpdatedAt = held.At,
            });
        }

        IQueryable<SeenRecordingRow> seenRow = db.SeenRecordings
            .Where(row => row.ViewerKey == entry.ViewerKey && row.SessionId == entry.RecordingId);
        if (seenAt is not { } at)
        {
            await seenRow.ExecuteDeleteAsync();
        }
        else if (!await seenRow.AnyAsync())
        {
            db.SeenRecordings.Add(new SeenRecordingRow
            {
                ViewerKey = entry.ViewerKey,
                SessionId = entry.RecordingId,
                SeenAt = at,
            });
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    private void OnLibraryChanged()
    {
        bool changed;
        lock (_gate)
            changed = SettleLocked();
        if (changed)
            Changed?.Invoke();
    }

    /// <summary>
    /// Brings viewing state in line with the library: a deleted recording drops out (its rows
    /// cascade with the session record), a reopened session becomes unseen for everyone, and a
    /// capture that finished applies the 30 s rule suspended while it was open. A finished
    /// duration never shrinks, so checking on every change is that rule.
    /// </summary>
    private bool SettleLocked()
    {
        var touched = new HashSet<Entry>();
        foreach (RecordingSummary summary in _library.All)
        {
            if (!summary.IsRecording)
                _complete.Add(summary.Id);
            else if (_complete.Remove(summary.Id))
                touched.UnionWith(_seen.Keys.Where(entry => entry.RecordingId == summary.Id));
        }

        foreach (Entry reopened in touched)
            _seen.Remove(reopened);

        // Until startup recovery ends, a recording that is missing may only be unread.
        if (_library.IsLoaded)
        {
            foreach (Entry entry in _positions.Keys.Union(_seen.Keys).ToArray())
            {
                RecordingSummary? summary = _library.Find(entry.RecordingId);
                if (summary is null)
                {
                    _positions.Remove(entry);
                    _seen.Remove(entry);
                    touched.Add(entry);
                }
                else if (summary is { IsRecording: false, DurationSeconds: double duration }
                    && double.IsFinite(duration)
                    && _positions.TryGetValue(entry, out Position position)
                    && IsNearEnd(position.Seconds, duration))
                {
                    MarkSeenLocked(entry);
                    touched.Add(entry);
                }
            }

            _complete.RemoveWhere(id => _library.Find(id) is null);
        }

        // Not awaited: library events are synchronous. FlushAsync observes the writes.
        foreach (Entry entry in touched)
            _ = EnqueueEntryLocked(entry);
        return touched.Count > 0;
    }

    private readonly record struct Entry(string ViewerKey, string RecordingId);

    private readonly record struct Position(double Seconds, DateTimeOffset At);
}
