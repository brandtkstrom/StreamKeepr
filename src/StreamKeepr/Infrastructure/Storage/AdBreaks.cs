using Microsoft.EntityFrameworkCore;
using StreamKeepr.Infrastructure.Records;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// The record store's <c>AdBreaks</c> table (ADR-0014, ADR-0019; session-store contract §7.3):
/// one row per Streamlink advertisement-break notice, keyed to its session so deleting the
/// session record cascades its ad breaks.
/// </summary>
public static class AdBreaks
{
    /// <summary>
    /// Inserts one ad-break row. A session without a record fails its foreign key, so an ad break
    /// never outlives or precedes its session.
    /// </summary>
    public static Task AppendAsync(
        IDbContextFactory<RecordStoreDbContext> contexts,
        string sessionId,
        int part,
        DateTimeOffset detectedAt,
        int announcedSeconds,
        CancellationToken ct) =>
        AppendRangeAsync(contexts, sessionId, [new AdBreak(part, detectedAt, announcedSeconds)], ct);

    /// <summary>Inserts several ad-break rows in one transaction.</summary>
    public static async Task AppendRangeAsync(
        IDbContextFactory<RecordStoreDbContext> contexts,
        string sessionId,
        IEnumerable<AdBreak> adBreaks,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(adBreaks);

        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        foreach (AdBreak adBreak in adBreaks)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(adBreak.Part, 1, nameof(adBreaks));
            if (!double.IsFinite(adBreak.AnnouncedSeconds) || adBreak.AnnouncedSeconds <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(adBreaks),
                    adBreak.AnnouncedSeconds,
                    "An ad-break length must be finite and positive.");
            }

            db.AdBreaks.Add(new AdBreakRow
            {
                SessionId = sessionId,
                Part = adBreak.Part,
                DetectedAt = adBreak.DetectedAt.ToUniversalTime(),
                AnnouncedSeconds = (int)Math.Round(adBreak.AnnouncedSeconds, MidpointRounding.AwayFromZero),
            });
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The session's ad breaks ordered by part, then <see cref="AdBreak.DetectedAt"/> (insertion
    /// order breaks ties). A session without breaks, or without a record, returns none.
    /// </summary>
    public static async Task<IReadOnlyList<AdBreak>> ReadAsync(
        IDbContextFactory<RecordStoreDbContext> contexts,
        string sessionId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct);
        return await ReadAsync(db, sessionId, ct);
    }

    internal static Task<List<AdBreak>> ReadAsync(
        RecordStoreDbContext db,
        string sessionId,
        CancellationToken ct) =>
        db.AdBreaks.AsNoTracking()
            .Where(row => row.SessionId == sessionId)
            .OrderBy(row => row.Part)
            .ThenBy(row => row.DetectedAt)
            .ThenBy(row => row.Id)
            .Select(row => new AdBreak(row.Part, row.DetectedAt, row.AnnouncedSeconds))
            .ToListAsync(ct);
}
