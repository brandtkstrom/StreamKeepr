using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Media;
using StreamKeepr.Infrastructure.Records;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// Owns the session records, the per-session locks, atomic index writes, and playlist stitching.
/// The recorder writes the part files; this store writes the session's record-store rows
/// (ADR-0014) and <c>index.m3u8</c>, and projects both into the <see cref="RecordingLibrary"/>.
/// </summary>
/// <remarks>
/// Every mutation takes <see cref="LockFor"/> for its session folder. Public methods never call
/// another locking method while holding a lock; the <c>*Core</c> helpers assume the caller holds it.
/// The record is the commit point: a lifecycle change counts once its row is written, and a
/// failed row write throws and leaves the previous record in place. While a session records,
/// its counts, size, and chapters are derived from the part playlists and never stored.
/// </remarks>
public sealed class SessionStore(
    IOptions<RecorderOptions> recorder,
    IOptions<StorageOptions> storage,
    IDbContextFactory<RecordStoreDbContext> contexts,
    RecordingLibrary library,
    TimeProvider clock,
    ILogger<SessionStore> logger,
    Func<TimeSpan, CancellationToken, Task> retryDelay)
    : IRecordedBroadcastStarts
{
    public const string IndexFileName = "index.m3u8";
    public const string ThumbnailFileName = "thumb.jpg";

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly IDbContextFactory<RecordStoreDbContext> _contexts = contexts;
    private readonly SessionRecords _records = new(contexts, logger);

    private string RecordingsRoot => storage.Value.RecordingsRoot;

    internal int MinTargetDuration => 2 * recorder.Value.SegmentSeconds;

    /// <summary>The one lock for a session. Entries stay for the life of the process: a lock cannot
    /// be removed safely while another caller may already hold a reference to it.</summary>
    public SemaphoreSlim LockFor(SessionScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return _locks.GetOrAdd(scope.Folder, _ => new SemaphoreSlim(1, 1));
    }

    /// <summary>
    /// Creates a session, or reopens the existing one. Never overwrites an existing record or
    /// its metadata history. A failed record write throws, so the recorder does not start.
    /// </summary>
    /// <exception cref="DuplicateStreamSessionException">
    /// A different session already records this broadcast. Refused before the folder is created.
    /// </exception>
    public async Task<SessionOpen> OpenAsync(Session session, LiveStream live, CancellationToken ct)
    {
        SessionScope scope = SessionScope.For(session);
        string directory = scope.Folder;
        var gate = LockFor(scope);
        await gate.WaitAsync(ct);
        try
        {
            if (await _records.FindAsync(session.Id, ct) is { } existing)
            {
                await ReopenCoreAsync(scope, existing, ct);

                // The folder's parts, not the caller's assumption, decide where recording continues:
                // a re-observed session appends after its last part instead of restarting at one
                // over media it already holds.
                SessionPartsRead parts = await ReadPartsAsync(directory, ct);
                int nextPart = parts.Parts.Count == 0
                    ? 1
                    : parts.Parts.Max(part => part.PartNumber) + 1;
                logger.LogInformation(
                    "Reopened session {SessionId} in {Directory}, continuing at part {Part}.",
                    session.Id,
                    directory,
                    nextPart);
                return new SessionOpen(Reopened: true, NextPart: nextPart);
            }

            // A stream id names one broadcast, so a second session for it is refused here and not
            // only by the insert below: the insert runs after the folder exists, and a refused
            // session must not leave a folder that nothing ever reads.
            if (await _records.FindIdForStreamAsync(session.Channel, session.StreamId, ct) is { } existingId)
            {
                logger.LogWarning(
                    "Refusing session {SessionId}: stream {StreamId} on {Channel} is already recorded by session {ExistingSessionId}.",
                    session.Id,
                    session.StreamId,
                    session.Channel,
                    existingId);
                throw new DuplicateStreamSessionException(session, existingId);
            }

            // The folder comes first: a failed insert leaves an empty folder that nothing
            // reads, and the next open inserts the record again.
            Directory.CreateDirectory(directory);
            var opened = new SessionRecord(
                session.Id,
                session.Channel,
                session.StreamId,
                session.StartedAt,
                SessionStatus.Recording,
                ImmutableList.Create(new MetadataChange(clock.GetUtcNow(), live.Title, live.Game)));
            await _records.CreateAsync(session, opened.Metadata, endedAt: null, ct);

            await UpsertLibraryAsync(directory, opened, ct);
            logger.LogInformation("Opened session {SessionId} in {Directory}.", session.Id, directory);
            return new SessionOpen(Reopened: false, NextPart: 1);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Records a session with a known metadata history without touching its folder, for the Mock
    /// seeder, which writes the part files itself and then finalizes Complete sessions. An
    /// <paramref name="endedAt"/> is kept by that finalize.
    /// </summary>
    public async Task SeedAsync(
        Session session,
        IReadOnlyList<MetadataChange> metadata,
        DateTimeOffset? endedAt,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(metadata);

        SessionScope scope = SessionScope.For(session);
        string directory = scope.Folder;
        var gate = LockFor(scope);
        await gate.WaitAsync(ct);
        try
        {
            await _records.CreateAsync(session, metadata, endedAt, ct);
            await UpsertLibraryAsync(
                directory,
                new SessionRecord(
                    session.Id,
                    session.Channel,
                    session.StreamId,
                    session.StartedAt,
                    SessionStatus.Recording,
                    metadata.ToImmutableList(),
                    endedAt),
                ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Returns a finalized session to Recording without touching its part files.</summary>
    public async Task ReopenAsync(Session session, CancellationToken ct)
    {
        SessionScope scope = SessionScope.For(session);
        string directory = scope.Folder;
        var gate = LockFor(scope);
        await gate.WaitAsync(ct);
        try
        {
            SessionRecord record = await RequireRecordAsync(session.Id, ct);
            await ReopenCoreAsync(scope, record, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Appends a title/game change. A repeated observation with the same title and game writes
    /// nothing. The latest entry is the session's current title and game. A failed write throws
    /// and changes nothing; the caller logs it and keeps recording.
    /// </summary>
    public async Task AppendMetadataAsync(Session session, LiveStream live, CancellationToken ct)
    {
        SessionScope scope = SessionScope.For(session);
        string directory = scope.Folder;
        var gate = LockFor(scope);
        await gate.WaitAsync(ct);
        try
        {
            SessionRecord record = await RequireRecordAsync(session.Id, ct);

            var latest = record.Metadata[^1];
            if (latest.Title == live.Title && latest.Game == live.Game)
                return;

            var change = new MetadataChange(clock.GetUtcNow(), live.Title, live.Game);
            await _records.AppendMetadataAsync(session.Id, change, ct);
            await UpsertLibraryAsync(
                directory, record with { Metadata = record.Metadata.Add(change) }, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Inserts one viewer sample row for the session (<see cref="ViewerSamples"/>). It needs no
    /// session lock: the row's foreign key makes a sample for a deleted or never-recorded session
    /// fail instead of resurrecting it, and it never touches the session folder.
    /// </summary>
    public Task AppendViewerSampleAsync(
        Session session, DateTimeOffset at, int count, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        return ViewerSamples.AppendAsync(
            _contexts,
            session.Id,
            new ViewerSample(ViewerSamples.OffsetSeconds(session.StartedAt, at), count),
            ct);
    }

    /// <summary>
    /// Inserts one ad-break row for the session (<see cref="AdBreaks"/>; session-store contract §7.3).
    /// Takes no session lock and never touches the session folder. A write failure logs one warning
    /// and never throws into the recorder job.
    /// </summary>
    public async Task AppendAdBreakAsync(
        Session session,
        int part,
        DateTimeOffset detectedAt,
        int announcedSeconds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);

        try
        {
            await AdBreaks.AppendAsync(_contexts, session.Id, part, detectedAt, announcedSeconds, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Could not store ad break ({Seconds}s) for session {SessionId} part {Part}; recording continues.",
                announcedSeconds,
                session.Id,
                part);
        }
    }

    /// <summary>
    /// Stitches every non-empty part into <c>index.m3u8</c> with one ENDLIST and marks the record
    /// Complete with its final aggregates. A session with no media is deleted. If the record
    /// write fails, the session stays Recording and startup recovery finalizes it.
    /// </summary>
    public async Task FinalizeAsync(Session session, CancellationToken ct)
    {
        SessionScope scope = SessionScope.For(session);
        string directory = scope.Folder;
        var gate = LockFor(scope);
        await gate.WaitAsync(ct);
        try
        {
            await FinalizeCoreAsync(scope, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Moves a finished thumbnail image into the session as <c>thumb.jpg</c>, records it, and
    /// refreshes the library. The thumbnail is written once and never replaced, because
    /// <c>/media</c> serves it as immutable. <paramref name="imagePath"/> must be on the
    /// recordings volume so the move is a rename. The image is consumed either way: returns
    /// false (and deletes it) when the session no longer exists or already has a thumbnail.
    /// </summary>
    public async Task<bool> SaveThumbnailAsync(
        SessionScope scope, string imagePath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);
        string directory = scope.Folder;
        string target = Path.Combine(directory, ThumbnailFileName);
        var gate = LockFor(scope);
        await gate.WaitAsync(ct);
        try
        {
            // A delete holds this lock while it removes the record, so the check is race-free.
            SessionRecord? record = await _records.FindAsync(scope.Id, ct);
            if (record is null || File.Exists(target))
            {
                File.Delete(imagePath);

                // A record write that failed after an earlier move left the file unrecorded;
                // the existing image is the thumbnail, so record it now.
                if (record is { HasThumbnail: false })
                    await RecordThumbnailAsync(directory, record, ct);

                return false;
            }

            File.Move(imagePath, target, overwrite: false);
            await RecordThumbnailAsync(directory, record, ct);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Reads the session's record and derives its library summary. Returns null when the session
    /// has no record. A Recording session's counts, size, and chapters come from its part
    /// playlists; a Complete session's come from its record, positioned on its index.
    /// </summary>
    public async Task<RecordingSummary?> SummarizeAsync(SessionScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        SessionRecord? record = await TryLoadAsync(scope, ct);
        return record is null ? null : await ProjectAsync(scope.Folder, record, ct);
    }

    /// <summary>
    /// Derives the summary of every recorded session under the recordings root for a library load.
    /// A session whose folder name is unsafe, whose folder is missing, or whose media cannot be
    /// read is logged and left out; its record is kept.
    /// </summary>
    public async Task<IReadOnlyList<RecordingSummary>> SummarizeAllAsync(CancellationToken ct)
    {
        IReadOnlyList<SessionRecord> records = await _records.AllAsync(ct);
        var summaries = new List<RecordingSummary>(records.Count);
        foreach (SessionRecord record in records)
        {
            ct.ThrowIfCancellationRequested();
            if (ScopeOf(record) is not { } scope)
                continue;

            string directory = scope.Folder;

            // A Recording projection reads no file when its folder is gone, so check first:
            // a session whose folder is missing is never listed.
            if (!Directory.Exists(directory))
            {
                logger.LogWarning(
                    "Not listing session {SessionId}: its folder {Directory} is missing.",
                    record.Id,
                    directory);
                continue;
            }

            try
            {
                summaries.Add(await ProjectAsync(directory, record, ct));
            }
            catch (Exception ex) when (IsProjectionFailure(ex))
            {
                logger.LogWarning(ex, "Skipping unreadable session in {Directory}.", directory);
            }
        }

        return summaries;
    }

    /// <summary>Every session record, for startup recovery. Order is unspecified.</summary>
    public Task<IReadOnlyList<SessionRecord>> LoadRecordsAsync(CancellationToken ct) =>
        _records.AllAsync(ct);

    /// <inheritdoc />
    public Task<DateTimeOffset?> FindStartedAtAsync(
        string channel, string streamId, CancellationToken ct) =>
        _records.FindStartedAtForStreamAsync(channel, streamId, ct);

    /// <summary>
    /// The scope of a record, or null when its channel or id would leave the recordings root. The
    /// unsafe case is logged here, once, where the identity is built.
    /// </summary>
    public SessionScope? ScopeOf(SessionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (SessionScope.TryCreate(RecordingsRoot, record.Channel, record.Id, out SessionScope? scope))
            return scope;

        logger.LogWarning(
            "Skipping session {SessionId}: its channel or id is not a safe folder name.", record.Id);
        return null;
    }

    /// <summary>
    /// Reads the session's record without taking the lock. Returns null when the session has no
    /// record; a record-store failure throws.
    /// </summary>
    public Task<SessionRecord?> TryLoadAsync(SessionScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return _records.FindAsync(scope.Id, ct);
    }

    /// <summary>
    /// Deletes a complete session's record, deciding under the session lock whether it may go: the
    /// record must exist, name the scope's channel, be complete, and pass <paramref name="precondition"/>.
    /// The caller removes the folder, the library entry and the resume position, because those are
    /// not the store's.
    /// </summary>
    /// <param name="precondition">
    /// An extra rule about the stored record, evaluated once the lock is held; null accepts every
    /// complete session. It sees the record itself, never a projection of it, so a rule cannot act
    /// on a stale copy of a flag another action has already changed.
    /// </param>
    public async Task<SessionDeleteOutcome> DeleteAsync(
        SessionScope scope, Func<SessionRecord, bool>? precondition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);

        SessionDeleteOutcome outcome;
        SemaphoreSlim gate = LockFor(scope);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            outcome = await DeleteLockedAsync(scope, precondition, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        return outcome;
    }

    private async Task<SessionDeleteOutcome> DeleteLockedAsync(
        SessionScope scope, Func<SessionRecord, bool>? precondition, CancellationToken ct)
    {
        SessionRecord? record = await TryLoadAsync(scope, ct).ConfigureAwait(false);
        if (record is null)
            return SessionDeleteOutcome.NotFound;

        // Ordinal on purpose: this compares the scope's folder name with the record's channel to
        // prove they address the same session. Loosening it would let a request delete the folder
        // named by its own path while the record it just deleted belongs to another channel.
        if (!string.Equals(record.Channel, scope.Channel, StringComparison.Ordinal))
            return SessionDeleteOutcome.ChannelMismatch;

        if (record.Status is not SessionStatus.Complete)
            return SessionDeleteOutcome.StillRecording;

        if (precondition is not null && !precondition(record))
            return SessionDeleteOutcome.RefusedByPrecondition;

        await DeleteRecordAsync(scope, ct).ConfigureAwait(false);
        return SessionDeleteOutcome.Deleted;
    }

    /// <summary>
    /// Deletes a session's record and, in the same statement, every row that cascades from it:
    /// metadata changes, chat, viewer samples, and the resume position. Then empties the
    /// write-ahead log so the deleted rows' earlier page images leave the disk
    /// (<c>secure_delete</c> already zeroes the database pages). The caller holds
    /// <see cref="LockFor"/> and removes the library entry and folder itself. A failed delete
    /// throws; a failed checkpoint only logs, because the delete is already committed.
    /// </summary>
    /// <remarks>
    /// This is the mechanism inside <see cref="DeleteAsync"/>, not a public entry point: calling
    /// it skips the channel, status and precondition refusals that make a delete safe. Internal so
    /// a test can delete an incomplete session to exercise the cascade; nothing in production has
    /// a reason to reach past <see cref="DeleteAsync"/>.
    /// </remarks>
    internal async Task DeleteRecordAsync(SessionScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await _records.DeleteAsync(scope.Id, ct);

        try
        {
            if (!_records.CheckpointWriteAheadLog())
            {
                logger.LogWarning(
                    "Deleted session {SessionId}, but an open reader or another checkpoint kept the write-ahead log from being emptied; its old rows stay in it until later writes reuse it.",
                    scope.Id);
            }
        }
        catch (Exception ex) when (RecordStoreFailures.IsStoreFailure(ex))
        {
            logger.LogWarning(ex,
                "Deleted session {SessionId}, but the write-ahead log could not be emptied; its old rows stay in it until later writes reuse it.",
                scope.Id);
        }
    }

    private async Task ReopenCoreAsync(SessionScope scope, SessionRecord record, CancellationToken ct)
    {
        string directory = scope.Folder;
        // The record changes first: a failed write leaves the session Complete with its index,
        // and a failed index delete afterwards leaves a Recording session that the next
        // finalize re-stitches.
        await _records.MarkRecordingAsync(record.Id, ct);

        string indexPath = Path.Combine(directory, IndexFileName);
        if (File.Exists(indexPath))
            File.Delete(indexPath);

        // The audio-only index stitches the same parts, so it goes with the session index; the
        // next finalize writes it again if the session still offers the rendition.
        string audioIndexPath = AudioRendition.IndexPath(directory);
        if (File.Exists(audioIndexPath))
            File.Delete(audioIndexPath);

        var reopened = record with
        {
            Status = SessionStatus.Recording,
            EndedAt = null,
            DurationSeconds = null,
            SizeBytes = null,
            PartCount = null,
            SegmentCount = null,
        };
        await UpsertLibraryAsync(directory, reopened, ct);
        logger.LogInformation("Reopened session {SessionId} in {Directory}.", reopened.Id, directory);
    }

    private async Task FinalizeCoreAsync(SessionScope scope, CancellationToken ct)
    {
        string directory = scope.Folder;

        // Callers hold the session lock, so ElapsedMs times the finalize work, not the wait.
        long startedAt = clock.GetTimestamp();
        SessionRecord record = await RequireRecordAsync(scope.Id, ct);
        SessionPartsRead read = await ReadPartsAsync(directory, ct);
        List<PartPlaylist> parts = StitchableParts(read, directory, refusePartsThatAreNotWhole: true);

        if (parts.Count == 0)
        {
            // The record goes first; a folder left behind by a failed delete is never read.
            await _records.DeleteAsync(record.Id, ct);
            library.Remove(record.Id);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);

            logger.LogInformation("Deleted empty session {SessionId}.", record.Id);
            return;
        }

        string index = PlaylistStitcher.Stitch(parts, MinTargetDuration, final: true);
        await WriteAtomicAsync(Path.Combine(directory, IndexFileName), index, ct);
        await TryWriteAudioOnlyIndexAsync(directory, parts, record.Id, ct);

        PlaylistTimeline timeline = PlaylistTimeline.Parse(index);
        var complete = record with
        {
            Status = SessionStatus.Complete,
            EndedAt = record.EndedAt ?? clock.GetUtcNow(),
            DurationSeconds = timeline.Duration,
            SizeBytes = MediaSize(directory),
            PartCount = parts.Count,
            SegmentCount = timeline.SegmentCount,
        };
        await _records.MarkCompleteAsync(complete, ct);

        // Project from the inputs already in memory instead of re-reading every part and the
        // index while the session lock is still held.
        TryUpsertLibrary(
            directory,
            () => ToSummary(
                complete, parts.Count, timeline.SegmentCount, complete.SizeBytes,
                timeline.Chapters(complete.Metadata)));

        logger.LogInformation(
            "Finalized session {SessionId} for {Channel} in {ElapsedMs:0} ms: {PartCount} parts, {SizeBytes} bytes in {Directory}.",
            complete.Id,
            complete.Channel,
            clock.GetElapsedTime(startedAt).TotalMilliseconds,
            parts.Count,
            complete.SizeBytes,
            directory);
    }

    /// <summary>
    /// Stitches the audio-only index beside the session index when every published part has its
    /// rendition (ADR-0023). The rendition is best effort: a session without it, or a rendition
    /// that cannot be read or written, finalizes normally and does not offer audio-only mode.
    /// </summary>
    private async Task TryWriteAudioOnlyIndexAsync(
        string directory, IReadOnlyList<PartPlaylist> parts, string sessionId, CancellationToken ct)
    {
        string path = AudioRendition.IndexPath(directory);
        try
        {
            SessionPartsRead audio = await ReadPartsAsync(PartFiles.AudioDirectory(directory), ct);
            if (AudioRendition.Match(parts, audio) is not { } audioParts)
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }

            string index = PlaylistStitcher.Stitch(audioParts, MinTargetDuration, final: true);
            await WriteAtomicAsync(path, index, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogWarning(
                ex,
                "Session {SessionId} finalized without its audio-only rendition; audio-only mode is not offered.",
                sessionId);
        }
    }

    private async Task<SessionRecord> RequireRecordAsync(string sessionId, CancellationToken ct) =>
        await _records.FindAsync(sessionId, ct)
            ?? throw new InvalidDataException($"Session {sessionId} has no record.");

    /// <summary>
    /// Sets the session's Kept flag and refreshes its library entry. Nothing is written when the
    /// flag already has that value. Open sessions can be kept too; the flag is not part of the
    /// reopen or finalize writes, so it survives both.
    /// </summary>
    public async Task SetKeptAsync(SessionScope scope, bool kept, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        string directory = scope.Folder;
        var gate = LockFor(scope);
        await gate.WaitAsync(ct);
        try
        {
            SessionRecord record = await RequireRecordAsync(scope.Id, ct);
            if (record.IsKept == kept)
                return;

            await _records.MarkKeptAsync(record.Id, kept, ct);
            await UpsertLibraryAsync(directory, record with { IsKept = kept }, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Adds a custom chapter to an open or complete session and refreshes its library entry, so
    /// the recording's live view picks it up. The Kept flag is untouched.
    /// </summary>
    /// <param name="startSeconds">A whole-second position (see <see cref="CustomChapterInput"/>).</param>
    /// <param name="title">A validated, trimmed title (see <see cref="CustomChapterInput"/>).</param>
    public Task<CustomChapter> AddCustomChapterAsync(
        SessionScope scope, int startSeconds, string title, CancellationToken ct) =>
        ChangeCustomChaptersAsync(
            scope,
            async record =>
            {
                CustomChapter added = await _records.AddCustomChapterAsync(
                    record.Id, startSeconds, title, clock.GetUtcNow(), ct);
                return (added, record.CustomChapters.Add(added));
            },
            ct);

    /// <summary>Renames one of the session's custom chapters and refreshes its library entry.</summary>
    /// <exception cref="KeyNotFoundException">The session has no custom chapter with that id.</exception>
    public Task RenameCustomChapterAsync(
        SessionScope scope, long chapterId, string title, CancellationToken ct) =>
        ChangeCustomChaptersAsync(
            scope,
            async record =>
            {
                RequireChapter(await _records.RenameCustomChapterAsync(record.Id, chapterId, title, ct));
                return (true, record.CustomChapters
                    .Select(chapter => chapter.Id == chapterId ? chapter with { Title = title } : chapter)
                    .ToImmutableList());
            },
            ct);

    /// <summary>Deletes one of the session's custom chapters and refreshes its library entry.</summary>
    /// <exception cref="KeyNotFoundException">The session has no custom chapter with that id.</exception>
    public Task DeleteCustomChapterAsync(SessionScope scope, long chapterId, CancellationToken ct) =>
        ChangeCustomChaptersAsync(
            scope,
            async record =>
            {
                RequireChapter(await _records.DeleteCustomChapterAsync(record.Id, chapterId, ct));
                return (true, record.CustomChapters.RemoveAll(chapter => chapter.Id == chapterId));
            },
            ct);

    /// <summary>
    /// Under the session lock: reads the record, applies <paramref name="change"/> (which stores
    /// the change and returns the session's chapters after it), then projects the record with
    /// those chapters. Nothing is read after the write commits, so a stored change is never
    /// reported as a failure.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The session has no record, e.g. it was just deleted.</exception>
    private async Task<T> ChangeCustomChaptersAsync<T>(
        SessionScope scope,
        Func<SessionRecord, Task<(T Result, ImmutableList<CustomChapter> Chapters)>> change,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        string directory = scope.Folder;
        var gate = LockFor(scope);
        await gate.WaitAsync(ct);
        try
        {
            SessionRecord record = await _records.FindAsync(scope.Id, ct)
                ?? throw new KeyNotFoundException($"Session {scope.Id} has no record.");
            (T result, ImmutableList<CustomChapter> chapters) = await change(record);
            await UpsertLibraryAsync(directory, record with { CustomChapters = chapters }, ct);
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    // Automatic chapters have no id, so they can never match: only custom chapters change.
    private static void RequireChapter(bool found)
    {
        if (!found)
            throw new KeyNotFoundException("That chapter is not a custom chapter of this recording.");
    }

    private async Task RecordThumbnailAsync(string directory, SessionRecord record, CancellationToken ct)
    {
        await _records.MarkThumbnailAsync(record.Id, ct);
        await UpsertLibraryAsync(directory, record with { HasThumbnail = true }, ct);
    }

    /// <summary>
    /// Derives a summary from a record. A Recording session is measured from its part
    /// playlists; a Complete session uses its stored aggregates, requires its index, and reads
    /// the index only to position chapters, so a session without title changes reads no file.
    /// </summary>
    private async Task<RecordingSummary> ProjectAsync(
        string directory, SessionRecord record, CancellationToken ct)
    {
        if (record.Status == SessionStatus.Recording)
        {
            SessionPartsRead read = await ReadPartsAsync(directory, ct);
            var parts = StitchableParts(read, directory, refusePartsThatAreNotWhole: false);
            var live = PlaylistTimeline.Parse(PlaylistStitcher.Stitch(parts, MinTargetDuration, final: false));
            return ToSummary(
                record, parts.Count, live.SegmentCount, MediaSize(directory),
                live.Chapters(record.Metadata));
        }

        // Never list a Complete session that cannot be played; recovery re-stitches a
        // missing index before the library loads.
        string indexPath = Path.Combine(directory, IndexFileName);
        if (!File.Exists(indexPath))
            throw MissingIndex(record);

        IReadOnlyList<Chapter> chapters = [];
        if (record.Metadata.Count > 1)
        {
            string index = await TryReadFileAsync(indexPath, ct) ?? throw MissingIndex(record);
            chapters = PlaylistTimeline.Parse(index).Chapters(record.Metadata);
        }

        return ToSummary(
            record, record.PartCount ?? 0, record.SegmentCount ?? 0, record.SizeBytes, chapters);
    }

    private static InvalidDataException MissingIndex(SessionRecord record) =>
        new($"Complete session {record.Id} has no index.");

    private static RecordingSummary ToSummary(
        SessionRecord record,
        int partCount,
        int segmentCount,
        long? sizeBytes,
        IReadOnlyList<Chapter> chapters)
    {
        bool complete = record.Status == SessionStatus.Complete;
        MetadataChange latest = record.Metadata[^1];
        return new RecordingSummary(
            record.Id,
            record.Channel,
            latest.Title,
            latest.Game,
            record.StartedAt,
            complete ? record.EndedAt : null,
            IsRecording: !complete,
            complete ? record.DurationSeconds : null,
            sizeBytes,
            partCount,
            segmentCount,
            record.HasThumbnail,
            ChapterTimeline.Merge(chapters, record.CustomChapters),
            HasChat: record.HasChatSession,
            IsKept: record.IsKept,
            StreamId: record.StreamId);
    }

    private async Task UpsertLibraryAsync(string directory, SessionRecord record, CancellationToken ct)
    {
        try
        {
            library.Upsert(await ProjectAsync(directory, record, ct));
        }
        catch (Exception ex) when (IsProjectionFailure(ex))
        {
            LogProjectionFailure(directory, ex);
        }
    }

    private void TryUpsertLibrary(string directory, Func<RecordingSummary> project)
    {
        try
        {
            library.Upsert(project());
        }
        catch (Exception ex) when (IsProjectionFailure(ex))
        {
            LogProjectionFailure(directory, ex);
        }
    }

    private void LogProjectionFailure(string directory, Exception exception) =>
        // The record mutation already succeeded. A projection failure must not turn a
        // recording command into a failure; recovery or the next update will rebuild the
        // summary once the media is readable.
        logger.LogWarning(
            exception, "Could not update the recording library for {Directory}.", directory);

    private static bool IsProjectionFailure(Exception ex) =>
        ex is FormatException or IOException or InvalidDataException
            or UnauthorizedAccessException or NotSupportedException;

    private async Task WriteAtomicAsync(string path, string content, CancellationToken ct)
    {
        string temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, content, ct);

        // Windows refuses the replace while another handle without delete sharing still holds
        // the destination (a scanner, an external reader). Retry the sharing violation only.
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 5 && IsSharingViolation(ex) && File.Exists(temp))
            {
                logger.LogDebug(
                    "Retrying atomic replace of {Path} after a sharing violation (attempt {Attempt}).",
                    path,
                    attempt);
                await retryDelay(TimeSpan.FromMilliseconds(10 * attempt), ct);
            }
        }
    }

    private static bool IsSharingViolation(Exception exception) =>
        exception is UnauthorizedAccessException
        || (exception is IOException io
            && (io.HResult & 0xFFFF) is 32 or 33); // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION

    private async Task<SessionPartsRead> ReadPartsAsync(string directory, CancellationToken ct) =>
        await SessionParts.ReadAsync(directory, FilePartPlaylistSource.Instance, logger, ct)
            .ConfigureAwait(false);

    /// <summary>
    /// The parts a caller may publish. A part that cannot be read always fails the caller. A part
    /// that is not whole fails a finalize that has something to publish — an index built over a
    /// half-written part skips the media its unfinished tail still holds — while a live summary
    /// tolerates one, because the recorder is still writing it.
    /// </summary>
    private static List<PartPlaylist> StitchableParts(
        SessionPartsRead read, string directory, bool refusePartsThatAreNotWhole)
    {
        var parts = new List<PartPlaylist>(read.Parts.Count);
        PartRead? notWhole = null;

        foreach (PartRead part in read.Parts)
        {
            if (part.Unreadable)
                ExceptionDispatchInfo.Capture(part.Failure).Throw();

            if (refusePartsThatAreNotWhole && part.Health == PartHealth.Malformed)
                notWhole ??= part;

            if (part.Parsed.HasSegments)
                parts.Add(new PartPlaylist(part.PartNumber, part.Text));
        }

        // A session with nothing to publish is deleted by the caller. Only a session that does
        // have media to publish has media to lose.
        if (notWhole is not null && parts.Count > 0)
        {
            throw new InvalidDataException(
                $"Part playlist {notWhole.Observation.Path} in {directory} is not whole; " +
                "refusing to publish an index that skips its media.");
        }

        return parts;
    }

    private static Task<string?> TryReadFileAsync(string path, CancellationToken ct) =>
        PartPlaylistReader.TryReadAllTextAsync(path, ct);

    /// <summary>
    /// The session's media bytes: its playlists' segments and init files and its index, plus the
    /// same files of its audio-only rendition (ADR-0023).
    /// </summary>
    private static long MediaSize(string directory) =>
        MediaFilesSize(directory) + MediaFilesSize(PartFiles.AudioDirectory(directory));

    private static long MediaFilesSize(string directory)
    {
        if (!Directory.Exists(directory))
            return 0;

        long total = 0;
        foreach (string path in Directory.EnumerateFiles(directory))
        {
            string name = Path.GetFileName(path);
            if (name == IndexFileName
                || name.EndsWith(".m4s", StringComparison.Ordinal)
                || (name.StartsWith("init_", StringComparison.Ordinal)
                    && name.EndsWith(".mp4", StringComparison.Ordinal)))
            {
                total += new FileInfo(path).Length;
            }
        }

        return total;
    }
}
