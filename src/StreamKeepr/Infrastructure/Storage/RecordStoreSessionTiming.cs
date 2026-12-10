using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Infrastructure.Records;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// Reads a session's timing from the record store: the chat session's stored lead-in, falling back
/// to <see cref="ChatOptions.LeadInSeconds"/>, and the session's advertisement breaks. Both are read
/// in one short-lived context rather than from two call sites; they are not read in one transaction.
/// </summary>
/// <param name="contexts">The record store to read.</param>
/// <param name="chatOptions">The configured lead-in used when a session stored none.</param>
public sealed class RecordStoreSessionTiming(
    IDbContextFactory<RecordStoreDbContext> contexts,
    IOptions<ChatOptions> chatOptions) : ISessionTimingReader
{
    /// <inheritdoc />
    public int DefaultLeadInSeconds => chatOptions.Value.LeadInSeconds;

    /// <inheritdoc />
    public async Task<SessionTiming> ReadAsync(SessionScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);

        await using RecordStoreDbContext db = await contexts.CreateDbContextAsync(ct)
            .ConfigureAwait(false);
        int? storedLeadIn = await db.ChatSessions.AsNoTracking()
            .Where(row => row.SessionId == scope.Id)
            .Select(row => (int?)row.LeadInSeconds)
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);
        IReadOnlyList<AdBreak> adBreaks = await AdBreaks.ReadAsync(db, scope.Id, ct)
            .ConfigureAwait(false);
        return new SessionTiming(storedLeadIn ?? DefaultLeadInSeconds, adBreaks);
    }
}
