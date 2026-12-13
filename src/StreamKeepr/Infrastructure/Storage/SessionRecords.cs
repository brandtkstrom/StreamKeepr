using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Records;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// The session tables of the record store (ADR-0014): <c>Sessions</c> and
/// <c>SessionMetadataChanges</c>. Each call is one short-lived context and one transaction.
/// Failures propagate; <see cref="SessionStore"/> owns the locking and the failure policy.
/// </summary>
internal sealed class SessionRecords(IDbContextFactory<RecordStoreDbContext> contexts, ILogger logger)
{
    public async Task<SessionRecord?> FindAsync(string sessionId, CancellationToken ct)
    {
        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        SessionRow? row = await db.Sessions.AsNoTracking()
            .SingleOrDefaultAsync(session => session.Id == sessionId, ct);
        if (row is null)
            return null;

        List<SessionMetadataChangeRow> metadata = await db.SessionMetadataChanges.AsNoTracking()
            .Where(change => change.SessionId == sessionId)
            .ToListAsync(ct);
        bool hasChat = await db.ChatSessions.AnyAsync(chat => chat.SessionId == sessionId, ct);
        List<CustomChapterRow> chapters = await db.CustomChapters.AsNoTracking()
            .Where(chapter => chapter.SessionId == sessionId)
            .ToListAsync(ct);
        return ToRecord(row, metadata, hasChat, chapters);
    }

    /// <summary>
    /// Every session, in no particular order. Four queries regardless of the count. A row
    /// without metadata cannot be projected; it is logged and left out, never deleted.
    /// </summary>
    public async Task<IReadOnlyList<SessionRecord>> AllAsync(CancellationToken ct)
    {
        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        List<SessionRow> rows = await db.Sessions.AsNoTracking().ToListAsync(ct);
        ILookup<string, SessionMetadataChangeRow> metadata =
            (await db.SessionMetadataChanges.AsNoTracking().ToListAsync(ct))
            .ToLookup(change => change.SessionId, StringComparer.Ordinal);
        HashSet<string> withChat = (await db.ChatSessions.AsNoTracking()
                .Select(chat => chat.SessionId)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        ILookup<string, CustomChapterRow> chapters =
            (await db.CustomChapters.AsNoTracking().ToListAsync(ct))
            .ToLookup(chapter => chapter.SessionId, StringComparer.Ordinal);

        var records = new List<SessionRecord>(rows.Count);
        foreach (SessionRow row in rows)
        {
            if (!metadata.Contains(row.Id))
            {
                logger.LogWarning("Skipping session {SessionId}: its record has no metadata.", row.Id);
                continue;
            }

            records.Add(ToRecord(row, metadata[row.Id], withChat.Contains(row.Id), chapters[row.Id]));
        }

        return records;
    }

    /// <summary>
    /// The id of the session already recording a broadcast, or <c>null</c> when it has none. A
    /// stream id names one broadcast, so this answers whether <paramref name="session"/> may open.
    /// Callers that create a folder check this first: a refused session must not leave one behind.
    /// </summary>
    public async Task<string?> FindIdForStreamAsync(
        string channel, string streamId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);

        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        return await ForStream(db, channel, streamId)
            .OrderBy(session => session.StartedAt)
            .ThenBy(session => session.Id)
            .Select(session => session.Id)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Inserts a Recording session and its metadata history in one transaction. An
    /// <paramref name="endedAt"/> is kept for the finalize that follows (Mock seeding only).
    /// </summary>
    /// <exception cref="DuplicateStreamSessionException">
    /// <paramref name="session"/> claims a broadcast that another session already records.
    /// </exception>
    public async Task CreateAsync(
        Session session,
        IReadOnlyList<MetadataChange> metadata,
        DateTimeOffset? endedAt,
        CancellationToken ct)
    {
        if (metadata.Count == 0)
            throw new ArgumentException("A session starts with at least one metadata entry.", nameof(metadata));

        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        if (await ForStream(db, session.Channel, session.StreamId)
                .OrderBy(row => row.StartedAt)
                .ThenBy(row => row.Id)
                .Select(row => row.Id)
                .FirstOrDefaultAsync(ct) is { } existingId)
        {
            throw new DuplicateStreamSessionException(session, existingId);
        }

        db.Sessions.Add(new SessionRow
        {
            Id = session.Id,
            Channel = session.Channel,
            StreamId = session.StreamId,
            StartedAt = session.StartedAt,
            Status = SessionStatus.Recording,
            EndedAt = endedAt,
        });
        db.SessionMetadataChanges.AddRange(metadata.Select(change => ToRow(session.Id, change)));

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            // The check above and this insert are not one atomic step, so a concurrent start can win
            // in between; the unique index then refuses the row. Report it as the duplicate the check
            // would have caught, and rethrow anything the index was not about.
            db.ChangeTracker.Clear();
            string? winner = await ForStream(db, session.Channel, session.StreamId)
                .OrderBy(row => row.StartedAt)
                .ThenBy(row => row.Id)
                .Select(row => row.Id)
                .FirstOrDefaultAsync(ct);

            if (winner is null)
            {
                throw;
            }

            throw new DuplicateStreamSessionException(session, winner);
        }
    }

    /// <summary>
    /// The sessions that claim one broadcast. The single expression of the uniqueness rule, so the
    /// pre-insert refusal and the pre-folder check in <see cref="SessionStore"/> cannot diverge.
    /// </summary>
    private static IQueryable<SessionRow> ForStream(
        RecordStoreDbContext db, string channel, string streamId) =>
        db.Sessions.Where(session => session.Channel == channel && session.StreamId == streamId);

    /// <summary>
    /// The start time of the session already recording this broadcast, if there is one. Uses
    /// <see cref="ForStream"/> so it names the same session the refusal would.
    /// </summary>
    public async Task<DateTimeOffset?> FindStartedAtForStreamAsync(
        string channel, string streamId, CancellationToken ct)
    {
        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        SessionRow? row = await ForStream(db, channel, streamId)
            .OrderBy(session => session.StartedAt)
            .FirstOrDefaultAsync(ct);
        return row is null ? null : row.StartedAt;
    }

    /// <summary>
    /// Whether a write was refused because a unique index already held the value. SQLite reports 2067
    /// (<c>SQLITE_CONSTRAINT_UNIQUE</c>) as the extended code; the primary code is the generic
    /// constraint failure, which a check constraint would match just as well.
    /// </summary>
    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 };

    public async Task AppendMetadataAsync(string sessionId, MetadataChange change, CancellationToken ct)
    {
        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        db.SessionMetadataChanges.Add(ToRow(sessionId, change));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Returns a session to Recording and clears its final aggregates.</summary>
    public async Task MarkRecordingAsync(string sessionId, CancellationToken ct)
    {
        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        int updated = await db.Sessions
            .Where(session => session.Id == sessionId)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(session => session.Status, SessionStatus.Recording)
                    .SetProperty(session => session.EndedAt, (DateTimeOffset?)null)
                    .SetProperty(session => session.DurationSeconds, (double?)null)
                    .SetProperty(session => session.SizeBytes, (long?)null)
                    .SetProperty(session => session.PartCount, (int?)null)
                    .SetProperty(session => session.SegmentCount, (int?)null),
                ct);
        EnsureUpdated(updated, sessionId);
    }

    /// <summary>Marks a session Complete with the aggregates its finalize computed.</summary>
    public async Task MarkCompleteAsync(SessionRecord complete, CancellationToken ct)
    {
        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        int updated = await db.Sessions
            .Where(session => session.Id == complete.Id)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(session => session.Status, SessionStatus.Complete)
                    .SetProperty(session => session.EndedAt, complete.EndedAt)
                    .SetProperty(session => session.DurationSeconds, complete.DurationSeconds)
                    .SetProperty(session => session.SizeBytes, complete.SizeBytes)
                    .SetProperty(session => session.PartCount, complete.PartCount)
                    .SetProperty(session => session.SegmentCount, complete.SegmentCount),
                ct);
        EnsureUpdated(updated, complete.Id);
    }

    public async Task MarkThumbnailAsync(string sessionId, CancellationToken ct)
    {
        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        int updated = await db.Sessions
            .Where(session => session.Id == sessionId)
            .ExecuteUpdateAsync(set => set.SetProperty(session => session.HasThumbnail, true), ct);
        EnsureUpdated(updated, sessionId);
    }

    public async Task MarkKeptAsync(string sessionId, bool kept, CancellationToken ct)
    {
        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        int updated = await db.Sessions
            .Where(session => session.Id == sessionId)
            .ExecuteUpdateAsync(set => set.SetProperty(session => session.IsKept, kept), ct);
        EnsureUpdated(updated, sessionId);
    }

    /// <summary>
    /// Inserts a custom chapter. A session without a record fails its foreign key, so a chapter
    /// never outlives or precedes its session.
    /// </summary>
    public async Task<CustomChapter> AddCustomChapterAsync(
        string sessionId, int startSeconds, string title, DateTimeOffset createdAt, CancellationToken ct)
    {
        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        var row = new CustomChapterRow
        {
            SessionId = sessionId,
            StartSeconds = startSeconds,
            Title = title,
            CreatedAt = createdAt,
        };
        db.CustomChapters.Add(row);
        await db.SaveChangesAsync(ct);
        return ToCustomChapter(row);
    }

    /// <summary>Renames one of the session's custom chapters; false when it has no such chapter.</summary>
    public async Task<bool> RenameCustomChapterAsync(
        string sessionId, long chapterId, string title, CancellationToken ct)
    {
        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        int updated = await db.CustomChapters
            .Where(chapter => chapter.SessionId == sessionId && chapter.Id == chapterId)
            .ExecuteUpdateAsync(set => set.SetProperty(chapter => chapter.Title, title), ct);
        return updated > 0;
    }

    /// <summary>Deletes one of the session's custom chapters; false when it has no such chapter.</summary>
    public async Task<bool> DeleteCustomChapterAsync(string sessionId, long chapterId, CancellationToken ct)
    {
        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        int deleted = await db.CustomChapters
            .Where(chapter => chapter.SessionId == sessionId && chapter.Id == chapterId)
            .ExecuteDeleteAsync(ct);
        return deleted > 0;
    }

    /// <summary>Deletes the session row; its metadata and other dependent rows cascade.</summary>
    public async Task DeleteAsync(string sessionId, CancellationToken ct)
    {
        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        await db.Sessions.Where(session => session.Id == sessionId).ExecuteDeleteAsync(ct);
    }

    /// <summary>See <see cref="RecordStoreConnection.CheckpointWriteAheadLog(IDbContextFactory{RecordStoreDbContext})"/>.</summary>
    public bool CheckpointWriteAheadLog() => RecordStoreConnection.CheckpointWriteAheadLog(contexts);

    private static void EnsureUpdated(int updated, string sessionId)
    {
        if (updated == 0)
            throw new InvalidDataException($"Session {sessionId} has no record.");
    }

    private static SessionMetadataChangeRow ToRow(string sessionId, MetadataChange change) => new()
    {
        SessionId = sessionId,
        At = change.At,
        Title = change.Title,
        Game = change.Game,
    };

    private static CustomChapter ToCustomChapter(CustomChapterRow row) =>
        new(row.Id, row.StartSeconds, row.Title, row.CreatedAt);

    private static SessionRecord ToRecord(
        SessionRow row,
        IEnumerable<SessionMetadataChangeRow> metadata,
        bool hasChat,
        IEnumerable<CustomChapterRow> chapters)
    {
        // Insertion order breaks ties between changes observed at the same instant.
        ImmutableList<MetadataChange> history = metadata
            .OrderBy(change => change.At)
            .ThenBy(change => change.Id)
            .Select(change => new MetadataChange(change.At, change.Title, change.Game))
            .ToImmutableList();
        if (history.IsEmpty)
            throw new InvalidDataException($"Session {row.Id} has no metadata.");

        return new SessionRecord(
            row.Id,
            row.Channel,
            row.StreamId,
            row.StartedAt,
            row.Status,
            history,
            row.EndedAt,
            row.DurationSeconds,
            row.SizeBytes,
            row.PartCount,
            row.SegmentCount,
            row.HasThumbnail,
            hasChat,
            row.IsKept)
        {
            CustomChapters = chapters.Select(ToCustomChapter).ToImmutableList(),
        };
    }
}
