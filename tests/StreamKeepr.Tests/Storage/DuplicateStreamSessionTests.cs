using Microsoft.EntityFrameworkCore;
using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Storage;

/// <summary>
/// A stream id names one broadcast, so <c>(Channel, StreamId)</c> is unique. The only way a second
/// session can claim one is the defensive <c>started_at</c> fallback in the event subscriber, which
/// substitutes the wall clock — a different start time for a broadcast already recorded.
/// </summary>
public sealed class DuplicateStreamSessionTests
{
    [Fact]
    public async Task A_second_session_for_one_broadcast_is_refused_and_leaves_no_folder()
    {
        using var context = new SessionStoreTestContext();
        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);
        Group group = GroupFor(context);

        DuplicateStreamSessionException refused = await Assert.ThrowsAsync<DuplicateStreamSessionException>(
            () => context.Store.OpenAsync(group.Duplicate, group.Live, CancellationToken.None));

        Assert.Equal(group.Duplicate.Id, refused.SessionId);
        Assert.Equal(context.Session.Id, refused.ExistingSessionId);
        Assert.Equal(context.Live.StreamId, refused.StreamId);
        Assert.Equal(context.Session.Channel, refused.Channel);

        // Refused before the folder: an empty folder would never be read again, because recovery
        // scans the record store and a folder without a record is ignored.
        Assert.False(Directory.Exists(group.Duplicate.Directory));

        RecordingSummary only = Assert.Single(context.Library.All);
        Assert.Equal(context.Session.Id, only.Id);
    }

    [Fact]
    public async Task Reopening_the_same_session_is_not_a_duplicate()
    {
        using var context = new SessionStoreTestContext();
        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);

        // Same id, so this is a reopen of the one session rather than a second claim on the stream.
        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);

        Assert.Equal(context.Session.Id, Assert.Single(context.Library.All).Id);
    }

    [Fact]
    public async Task Each_broadcast_of_a_channel_is_its_own_session()
    {
        using var context = new SessionStoreTestContext();
        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);

        // A later broadcast, so "newest first" is unambiguous rather than a tie broken by id.
        LiveStream next = context.Live with
        {
            StreamId = "987654321",
            StartedAt = context.Live.StartedAt.AddHours(1),
        };
        Session nextSession = Session.For(next, context.Session.Channel, context.Root);

        await context.Store.OpenAsync(nextSession, next, CancellationToken.None);

        Assert.Equal(
            [nextSession.Id, context.Session.Id],
            context.Library.All.Select(summary => summary.Id));
        Assert.Equal(nextSession.Id, context.Library.FindByStreamId("987654321")?.Id);
        Assert.Equal(context.Session.Id, context.Library.FindByStreamId(context.Live.StreamId)?.Id);
    }

    [Fact]
    public async Task The_record_store_refuses_a_second_row_for_one_broadcast()
    {
        // The store's refusal is a check followed by an insert, so two racing starts can both pass
        // the check. The unique index is what settles that race, and it is asserted directly here
        // because the losing path has no seam to pause between the two statements.
        using var context = new SessionStoreTestContext();
        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);
        Group group = GroupFor(context);

        await using RecordStoreDbContext db = await context.RecordStore.Contexts.CreateDbContextAsync();
        db.Sessions.Add(new SessionRow
        {
            Id = group.Duplicate.Id,
            Channel = context.Session.Channel,
            StreamId = context.Live.StreamId,
            StartedAt = group.Duplicate.StartedAt,
            Status = SessionStatus.Recording,
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(context.Session.Id, Assert.Single(context.Library.All).Id);
    }

    [Fact]
    public async Task Sessions_recorded_before_the_stream_id_was_populated_are_not_a_pair()
    {
        // The index is filtered on a non-empty stream id: rows written before the column carried a
        // value all hold '', and two of them in one channel are two broadcasts, not one.
        using var context = new SessionStoreTestContext();
        await using RecordStoreDbContext db = await context.RecordStore.Contexts.CreateDbContextAsync();

        foreach (string id in new[] { "20260101T000000Z_1", "20260102T000000Z_1" })
        {
            db.Sessions.Add(new SessionRow
            {
                Id = id,
                Channel = context.Session.Channel,
                StreamId = string.Empty,
                StartedAt = SessionStoreTestContext.StartedAt,
                Status = SessionStatus.Complete,
            });
        }

        await db.SaveChangesAsync();

        await using RecordStoreDbContext check = await context.RecordStore.Contexts.CreateDbContextAsync();
        Assert.Equal(2, await check.Sessions.CountAsync());
    }

    /// <summary>The same broadcast observed again at a later wall-clock time: a new id, one stream.</summary>
    private static Group GroupFor(SessionStoreTestContext context)
    {
        LiveStream duplicate = context.Live with
        {
            StartedAt = SessionStoreTestContext.StartedAt.AddMinutes(3),
            Title = "The same broadcast",
        };
        return new Group(duplicate, Session.For(duplicate, context.Session.Channel, context.Root));
    }

    private sealed record Group(LiveStream Live, Session Duplicate);
}
