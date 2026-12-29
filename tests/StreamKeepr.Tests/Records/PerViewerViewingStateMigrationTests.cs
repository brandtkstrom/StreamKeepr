using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Records;

public sealed class PerViewerViewingStateMigrationTests
{
    private const string Before = "20261219065737_ChatMessageUserIndex";
    private static readonly DateTimeOffset At = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Shared_positions_become_the_signed_out_viewers_and_a_copy_waits_to_be_claimed()
    {
        using var records = new TestRecordStore();
        // The store never creates its own file outside startup.
        await File.WriteAllBytesAsync(records.DatabasePath, []);
        await using (RecordStoreDbContext db = records.Contexts.CreateDbContext())
        {
            await db.GetService<IMigrator>().MigrateAsync(Before);
            db.Sessions.Add(new SessionRow
            {
                Id = "r1",
                Channel = "ann",
                StreamId = "1",
                StartedAt = At,
                Status = SessionStatus.Complete,
            });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync(
                $"""INSERT INTO "ResumePositions" ("SessionId", "PositionSeconds", "UpdatedAt") VALUES ('r1', 42.5, {At.UtcTicks})""");
        }

        await records.StartAsync();

        await using RecordStoreDbContext after = records.Contexts.CreateDbContext();
        ResumePositionRow shared = await after.ResumePositions.SingleAsync();
        Assert.Equal((Viewer.SignedOut.Key, "r1", 42.5, At), (shared.ViewerKey, shared.SessionId, shared.PositionSeconds, shared.UpdatedAt));
        UnclaimedResumePositionRow copy = await after.UnclaimedResumePositions.SingleAsync();
        Assert.Equal(("r1", 42.5, At), (copy.SessionId, copy.PositionSeconds, copy.UpdatedAt));
        Assert.Empty(await after.SeenRecordings.ToListAsync());
        Assert.False(after.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task A_fresh_database_has_nothing_to_claim()
    {
        using var records = new TestRecordStore();
        await records.StartAsync();

        await using RecordStoreDbContext db = records.Contexts.CreateDbContext();
        Assert.Empty(await db.UnclaimedResumePositions.ToListAsync());
    }

    [Fact]
    public async Task Going_back_keeps_the_shared_positions()
    {
        using var records = new TestRecordStore();
        await records.StartAsync();
        await using RecordStoreDbContext db = records.Contexts.CreateDbContext();
        db.Sessions.Add(new SessionRow
        {
            Id = "r1",
            Channel = "ann",
            StreamId = "1",
            StartedAt = At,
            Status = SessionStatus.Complete,
        });
        db.ResumePositions.Add(new ResumePositionRow { ViewerKey = Viewer.SignedOut.Key, SessionId = "r1", PositionSeconds = 1, UpdatedAt = At });
        db.ResumePositions.Add(new ResumePositionRow { ViewerKey = "1001", SessionId = "r1", PositionSeconds = 2, UpdatedAt = At });
        await db.SaveChangesAsync();

        await db.GetService<IMigrator>().MigrateAsync(Before);

        Assert.Equal([1d], await db.Database.SqlQuery<double>($"""SELECT "PositionSeconds" AS "Value" FROM "ResumePositions" """).ToListAsync());
    }
}
