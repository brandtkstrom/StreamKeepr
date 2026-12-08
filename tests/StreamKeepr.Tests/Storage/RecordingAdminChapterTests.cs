using Microsoft.EntityFrameworkCore;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Storage;

// Custom chapters through the admin seam (#461): storage, merge into the library projection,
// validation, authorization, and the library refresh that reaches open views.
public sealed partial class RecordingAdminTests
{
    [Fact]
    public async Task Adding_a_chapter_floors_the_position_trims_the_title_and_refreshes_the_library_once()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        int changes = 0;
        context.Library.Changed += () => changes++;

        Chapter added = await admin.AddChapterAsync(context.Session.Id, 42.9, "  Boss fight ", Admin, Ct);

        Assert.True(added.IsCustom);
        Assert.Equal(42, added.StartSeconds);
        Assert.Equal("Boss fight", added.Title);
        Assert.Equal("", added.Game);
        Assert.Equal(1, changes);
        Assert.Equal([added], context.Library.Find(context.Session.Id)!.Chapters);
    }

    [Fact]
    public async Task A_custom_chapter_is_stored_and_survives_a_library_reload()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        Chapter added = await admin.AddChapterAsync(context.Session.Id, 0, "Intro", Admin, Ct);

        RecordingSummary reloaded = Assert.Single(
            await context.CreateStore(context.CreateLibrary()).SummarizeAllAsync(context.Root, Ct));

        Chapter stored = Assert.Single(reloaded.Chapters);
        Assert.Equal(added, stored);
        Assert.Equal(0, stored.StartSeconds);
    }

    [Fact]
    public async Task Custom_chapters_merge_with_automatic_chapters_automatic_first_at_the_same_second()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        context.WritePart(1, PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 60));
        context.WriteSegment(1, 1, 10);
        await context.Store.OpenAsync(context.Session, context.Live, Ct);
        context.Clock.Advance(TimeSpan.FromSeconds(10));
        await context.Store.AppendMetadataAsync(context.Session, context.Metadata("Auto", "Game"), Ct);

        await admin.AddChapterAsync(context.Session.Id, 30, "Later", Admin, Ct);
        context.Clock.Advance(TimeSpan.FromSeconds(1));
        await admin.AddChapterAsync(context.Session.Id, 0.5, "First custom", Admin, Ct);
        context.Clock.Advance(TimeSpan.FromSeconds(1));
        await admin.AddChapterAsync(context.Session.Id, 0, "Second custom", Admin, Ct);

        Assert.Equal(
            [("Auto", false), ("First custom", true), ("Second custom", true), ("Later", true)],
            context.Library.Find(context.Session.Id)!.Chapters.Select(chapter => (chapter.Title, chapter.IsCustom)));

        context.Clock.Advance(TimeSpan.FromMinutes(1));
        await context.Store.FinalizeAsync(context.Session, Ct);
        Assert.Equal(
            ["Auto", "First custom", "Second custom", "Later"],
            context.Library.Find(context.Session.Id)!.Chapters.Select(chapter => chapter.Title));
    }

    [Fact]
    public async Task An_open_session_takes_custom_chapters_and_keeps_them_through_finalize()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        context.WritePart(1, PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 60));
        context.WriteSegment(1, 1, 10);
        await context.Store.OpenAsync(context.Session, context.Live, Ct);

        Chapter added = await admin.AddChapterAsync(context.Session.Id, 12, "Live moment", Admin, Ct);
        Assert.True(context.Library.Find(context.Session.Id)!.IsRecording);
        Assert.Equal([added], context.Library.Find(context.Session.Id)!.Chapters);

        context.Clock.Advance(TimeSpan.FromMinutes(1));
        await context.Store.FinalizeAsync(context.Session, Ct);
        Assert.Equal([added], context.Library.Find(context.Session.Id)!.Chapters);
    }

    [Fact]
    public async Task Rename_and_delete_change_only_the_addressed_chapter_and_refresh_the_library()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        Chapter first = await admin.AddChapterAsync(context.Session.Id, 5, "One", Admin, Ct);
        Chapter second = await admin.AddChapterAsync(context.Session.Id, 9, "Two", Admin, Ct);
        int changes = 0;
        context.Library.Changed += () => changes++;

        await admin.RenameChapterAsync(context.Session.Id, first.CustomId!.Value, " Renamed ", Admin, Ct);
        Assert.Equal(
            ["Renamed", "Two"],
            context.Library.Find(context.Session.Id)!.Chapters.Select(chapter => chapter.Title));

        await admin.DeleteChapterAsync(context.Session.Id, second.CustomId!.Value, Admin, Ct);
        Chapter remaining = Assert.Single(context.Library.Find(context.Session.Id)!.Chapters);
        Assert.Equal(first with { Title = "Renamed" }, remaining);
        Assert.Equal(2, changes);

        RecordingSummary stored = (await context.Store.SummarizeAsync(context.Directory, Ct))!;
        Assert.Equal([remaining], stored.Chapters);
    }

    [Fact]
    public async Task Automatic_chapters_and_unknown_ids_cannot_be_renamed_or_deleted()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        context.WritePart(1, PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 60));
        context.WriteSegment(1, 1, 10);
        await context.Store.OpenAsync(context.Session, context.Live, Ct);
        context.Clock.Advance(TimeSpan.FromSeconds(10));
        await context.Store.AppendMetadataAsync(context.Session, context.Metadata("Auto", "Game"), Ct);
        Chapter automatic = Assert.Single(context.Library.Find(context.Session.Id)!.Chapters);
        Assert.Null(automatic.CustomId);

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            admin.RenameChapterAsync(context.Session.Id, 1, "Hijacked", Admin, Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            admin.DeleteChapterAsync(context.Session.Id, 1, Admin, Ct));

        Assert.Equal([automatic], context.Library.Find(context.Session.Id)!.Chapters);
    }

    [Fact]
    public async Task A_chapter_of_another_recording_cannot_be_renamed_or_deleted()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        Chapter mine = await admin.AddChapterAsync(context.Session.Id, 5, "Mine", Admin, Ct);
        await using (RecordStoreDbContext db = context.RecordStore.Contexts.CreateDbContext())
        {
            // A second session row with its own chapter, whose id the first recording must not reach.
            SessionRow original = await db.Sessions.AsNoTracking().SingleAsync(Ct);
            db.Sessions.Add(new SessionRow
            {
                Id = "other-session",
                Channel = original.Channel,
                StreamId = "other-stream",
                StartedAt = original.StartedAt,
                Status = original.Status,
            });
            db.CustomChapters.Add(new CustomChapterRow
            {
                SessionId = "other-session",
                StartSeconds = 1,
                Title = "Theirs",
                CreatedAt = context.Clock.GetUtcNow(),
            });
            await db.SaveChangesAsync(Ct);
        }

        long theirs;
        await using (RecordStoreDbContext db = context.RecordStore.Contexts.CreateDbContext())
            theirs = (await db.CustomChapters.SingleAsync(row => row.SessionId == "other-session", Ct)).Id;

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            admin.RenameChapterAsync(context.Session.Id, theirs, "Hijacked", Admin, Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            admin.DeleteChapterAsync(context.Session.Id, theirs, Admin, Ct));

        await using RecordStoreDbContext check = context.RecordStore.Contexts.CreateDbContext();
        Assert.Equal("Theirs", (await check.CustomChapters.SingleAsync(row => row.Id == theirs, Ct)).Title);
        Assert.Equal([mine], context.Library.Find(context.Session.Id)!.Chapters);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task Adding_at_a_negative_or_non_finite_position_is_rejected_and_stores_nothing(double position)
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            admin.AddChapterAsync(context.Session.Id, position, "Title", Admin, Ct));

        Assert.Equal(0, await CountCustomChaptersAsync(context));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task A_blank_or_too_long_title_is_rejected_on_add_and_rename(string? blank)
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        Chapter chapter = await admin.AddChapterAsync(context.Session.Id, 1, "Kept title", Admin, Ct);
        string tooLong = new('a', CustomChapterInput.MaxTitleLength + 1);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            admin.AddChapterAsync(context.Session.Id, 1, blank!, Admin, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            admin.AddChapterAsync(context.Session.Id, 1, tooLong, Admin, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            admin.RenameChapterAsync(context.Session.Id, chapter.CustomId!.Value, blank!, Admin, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            admin.RenameChapterAsync(context.Session.Id, chapter.CustomId!.Value, tooLong, Admin, Ct));

        Assert.Equal([chapter], context.Library.Find(context.Session.Id)!.Chapters);
        Assert.Equal(1, await CountCustomChaptersAsync(context));
    }

    [Fact]
    public async Task Chapter_operations_require_an_authenticated_admin()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        Chapter chapter = await admin.AddChapterAsync(context.Session.Id, 1, "Mine", Admin, Ct);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            admin.AddChapterAsync(context.Session.Id, 2, "Anon", Anonymous, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            admin.RenameChapterAsync(context.Session.Id, chapter.CustomId!.Value, "Anon", Anonymous, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            admin.DeleteChapterAsync(context.Session.Id, chapter.CustomId!.Value, Anonymous, Ct));

        Assert.Equal([chapter], context.Library.Find(context.Session.Id)!.Chapters);
    }

    [Fact]
    public async Task Chapter_operations_on_an_unknown_recording_are_not_found()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            admin.AddChapterAsync("no-such-session", 1, "Title", Admin, Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            admin.RenameChapterAsync("no-such-session", 1, "Title", Admin, Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            admin.DeleteChapterAsync("no-such-session", 1, Admin, Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Chapter_operations_leave_the_kept_flag_alone(bool kept)
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        await admin.SetKeptAsync(context.Session.Id, kept, Admin, Ct);

        Chapter chapter = await admin.AddChapterAsync(context.Session.Id, 1, "One", Admin, Ct);
        Assert.Equal(kept, context.Library.Find(context.Session.Id)!.IsKept);
        await admin.RenameChapterAsync(context.Session.Id, chapter.CustomId!.Value, "Two", Admin, Ct);
        Assert.Equal(kept, context.Library.Find(context.Session.Id)!.IsKept);
        await admin.DeleteChapterAsync(context.Session.Id, chapter.CustomId!.Value, Admin, Ct);
        Assert.Equal(kept, context.Library.Find(context.Session.Id)!.IsKept);

        Assert.Equal(kept, (await context.Store.SummarizeAsync(context.Directory, Ct))!.IsKept);
    }

    [Fact]
    public async Task The_delete_core_used_by_retention_cascades_custom_chapters()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        IRecordingDeleter deleter = admin;
        await SeedCompleteAsync(context);
        await admin.AddChapterAsync(context.Session.Id, 1, "One", Admin, Ct);
        Assert.Equal(1, await CountCustomChaptersAsync(context));

        Assert.True(await deleter.TryDeleteAsync(context.Session.Id, Ct));

        Assert.Equal(0, await CountCustomChaptersAsync(context));
    }

    private static async Task<int> CountCustomChaptersAsync(SessionStoreTestContext context)
    {
        await using RecordStoreDbContext db = context.RecordStore.Contexts.CreateDbContext();
        return await db.CustomChapters.CountAsync(Ct);
    }
}
