using System.Data.Common;
using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Hosting;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Tests.Hosting;
using StreamKeepr.Tests.Records;
using StreamKeepr.Ui;
using StreamKeepr.Tests.Ui;

namespace StreamKeepr.Tests.Storage;

public sealed partial class RecordingAdminTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task Delete_requires_an_authenticated_admin()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            admin.DeleteAsync(context.Session.Id, Anonymous, Ct));

        Assert.NotNull(context.Library.Find(context.Session.Id));
        Assert.True(Directory.Exists(context.Directory));
    }

    [Fact]
    public async Task Delete_removes_the_folder_library_entry_and_progress()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(
            context, out TestStorageMonitor storage, out TestViewingStore viewing, out _);
        await SeedCompleteAsync(context);
        SemaphoreSlim gateBefore = context.Store.LockFor(context.Scope);
        int libraryChanges = 0;
        context.Library.Changed += () => libraryChanges++;
        await viewing.SavePositionAsync(Viewer.SignedOut, context.Session.Id, 1);
        Assert.Equal(1, viewing.ResumePosition(Viewer.SignedOut, context.Session.Id));

        await admin.DeleteAsync(context.Session.Id, Admin, Ct);

        Assert.Null(context.Library.Find(context.Session.Id));
        Assert.False(Directory.Exists(context.Directory));
        Assert.Null(viewing.ResumePosition(Viewer.SignedOut, context.Session.Id));
        Assert.Contains(context.Session.Id, viewing.Forgotten);
        Assert.Equal(1, storage.Refreshes);
        Assert.Equal(1, libraryChanges);
        // The lock entry survives the delete: removing it would let a caller that already holds a
        // reference share the folder with one that takes a fresh entry.
        Assert.Same(gateBefore, context.Store.LockFor(context.Scope));
    }

    [Fact]
    public async Task A_users_delete_returns_to_the_caller_while_its_blocking_work_runs()
    {
        // The caller is a Blazor circuit: work that blocked it would freeze the page.
        using var context = new SessionStoreTestContext();
        await SeedCompleteAsync(context);
        using var release = new ManualResetEventSlim();
        var admin = new RecordingAdmin(
            context.Library,
            context.Store,
            new TestViewingStore(),
            new BlockingLeaseRegistry(release),
            new TestStorageMonitor(),
            Options.Create(new StorageOptions { RecordingsRoot = context.Root }),
            NullLogger<RecordingAdmin>.Instance);

        Task delete = admin.DeleteAsync(context.Session.Id, Admin, Ct);
        bool finishedBeforeReturning = delete.IsCompleted;
        release.Set();
        await delete;

        Assert.False(finishedBeforeReturning);
        Assert.False(Directory.Exists(context.Directory));
    }

    /// <summary>Blocks its thread, as the folder delete does. The timeout only bounds a failing test.</summary>
    private sealed class BlockingLeaseRegistry(ManualResetEventSlim release) : IExportLeaseRegistry
    {
        private readonly ExportLeaseRegistry _inner = new();

        public IDisposable Acquire(string recordingId) => _inner.Acquire(recordingId);

        public bool IsLeased(string recordingId) => _inner.IsLeased(recordingId);

        public IDisposable? TryBeginDelete(string recordingId)
        {
            release.Wait(TimeSpan.FromSeconds(5));
            return _inner.TryBeginDelete(recordingId);
        }
    }

    [Fact]
    public async Task Delete_removes_the_viewer_samples_with_the_session()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        await context.Store.AppendViewerSampleAsync(
            context.Session, SessionStoreTestContext.StartedAt.AddSeconds(30), 9, Ct);
        Assert.Single(await ViewerSamples.ReadAsync(context.RecordStore.Contexts, context.Session.Id, Ct));

        await admin.DeleteAsync(context.Session.Id, Admin, Ct);

        Assert.Empty(await ViewerSamples.ReadAsync(context.RecordStore.Contexts, context.Session.Id, Ct));
        await Assert.ThrowsAsync<DbUpdateException>(() =>
            context.Store.AppendViewerSampleAsync(
                context.Session, SessionStoreTestContext.StartedAt.AddSeconds(90), 9, Ct));
        Assert.False(Directory.Exists(context.Directory));
    }

    [Fact]
    public async Task Delete_removes_the_stored_resume_position_with_the_session()
    {
        using var context = new SessionStoreTestContext();
        await SeedCompleteAsync(context);
        context.Library.MarkLoaded();
        using var viewing = new ViewingStore(
            context.Library,
            context.RecordStore.Contexts,
            await context.RecordStore.StartAsync(),
            context.Clock,
            NullLogger<ViewingStore>.Instance);
        await viewing.LoadAsync(Ct);
        await viewing.SavePositionAsync(Viewer.SignedOut, context.Session.Id, 1);
        var admin = new RecordingAdmin(
            context.Library,
            context.Store,
            viewing,
            new ExportLeaseRegistry(),
            new TestStorageMonitor(),
            Options.Create(new StorageOptions { RecordingsRoot = context.Root }),
            NullLogger<RecordingAdmin>.Instance);

        await admin.DeleteAsync(context.Session.Id, Admin, Ct);
        await viewing.FlushAsync(Ct);

        Assert.Null(viewing.ResumePosition(Viewer.SignedOut, context.Session.Id));
        await using RecordStoreDbContext db = context.RecordStore.Contexts.CreateDbContext();
        Assert.Empty(await db.ResumePositions.ToListAsync(Ct));
    }

    [Fact]
    public async Task Delete_leaves_no_trace_of_the_session_in_the_database_files()
    {
        const string title = "Zebra-quartz unrepeatable title";
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        context.WritePart(
            1,
            PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 60));
        context.WriteSegment(1, 1, 10);
        await context.Store.OpenAsync(context.Session, context.Live with { Title = title }, Ct);
        await context.Store.FinalizeAsync(context.Session, Ct);
        Assert.Contains(title, RecordStoreFiles.Text(context.RecordStore.DatabasePath), StringComparison.Ordinal);

        // Another open connection, as the running app always has, keeps SQLite from emptying
        // the write-ahead log on its own when the delete's connection closes.
        await using var other = new SqliteConnection(RecordStoreConnection.ConnectionString(
            context.RecordStore.DatabasePath, SqliteOpenMode.ReadWrite));
        await other.OpenAsync(Ct);
        await using (SqliteCommand read = other.CreateCommand())
        {
            read.CommandText = "SELECT COUNT(*) FROM Sessions;";
            await read.ExecuteScalarAsync(Ct);
        }

        await admin.DeleteAsync(context.Session.Id, Admin, Ct);

        Assert.DoesNotContain(title, RecordStoreFiles.Text(context.RecordStore.DatabasePath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delete_completes_and_logs_an_orphan_folder_it_cannot_remove()
    {
        // Unix permissions make the folder undeletable; CI runs on Linux.
        if (OperatingSystem.IsWindows())
            return;

        using var context = new SessionStoreTestContext();
        var logs = new ListLoggerProvider();
        RecordingAdmin admin = CreateAdmin(
            context, out TestStorageMonitor storage, out TestViewingStore viewing, out _,
            new LoggerFactory([logs]).CreateLogger<RecordingAdmin>());
        await SeedCompleteAsync(context);
        await viewing.SavePositionAsync(Viewer.SignedOut, context.Session.Id, 1);
        string channelDirectory = Path.GetDirectoryName(context.Directory)!;
        UnixFileMode mode = File.GetUnixFileMode(channelDirectory);
        File.SetUnixFileMode(channelDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            await admin.DeleteAsync(context.Session.Id, Admin, Ct);
        }
        finally
        {
            File.SetUnixFileMode(channelDirectory, mode);
        }

        Assert.True(Directory.Exists(context.Directory));
        Assert.Null(context.Library.Find(context.Session.Id));
        Assert.Null(viewing.ResumePosition(Viewer.SignedOut, context.Session.Id));
        Assert.Equal(1, storage.Refreshes);
        CapturedLogEntry orphan = Assert.Single(
            logs.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains(context.Directory, orphan.Message, StringComparison.Ordinal);

        // A restart lists only what the record store holds, so the orphan folder stays hidden.
        var restarted = new RecordingLibrary(context.Clock, NullLogger<RecordingLibrary>.Instance);
        await restarted.LoadAsync(context.Root, context.CreateStore(restarted), Ct);
        Assert.Null(restarted.Find(context.Session.Id));
        Assert.Empty(await context.Store.LoadRecordsAsync(Ct));
    }

    [Fact]
    public async Task A_failed_record_delete_keeps_the_recording_listed_and_intact()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(
            context, out TestStorageMonitor storage, out TestViewingStore viewing, out _);
        await SeedCompleteAsync(context);
        RecordingSummary listed = context.Library.Find(context.Session.Id)!;
        await viewing.SavePositionAsync(Viewer.SignedOut, context.Session.Id, 1);
        context.Records.WritesFailing = true;

        await Assert.ThrowsAnyAsync<DbException>(() =>
            admin.DeleteAsync(context.Session.Id, Admin, Ct));

        Assert.Same(listed, context.Library.Find(context.Session.Id));
        Assert.True(Directory.Exists(context.Directory));
        Assert.Equal(1, viewing.ResumePosition(Viewer.SignedOut, context.Session.Id));
        Assert.Equal(0, storage.Refreshes);
        context.Records.WritesFailing = false;
        Assert.NotNull(await context.Store.TryLoadAsync(context.Scope, Ct));
    }

    [Fact]
    public async Task A_failed_record_delete_keeps_the_resume_position()
    {
        using var context = new SessionStoreTestContext();
        await SeedCompleteAsync(context);
        context.Library.MarkLoaded();
        using var viewing = new ViewingStore(
            context.Library,
            context.RecordStore.Contexts,
            await context.RecordStore.StartAsync(),
            context.Clock,
            NullLogger<ViewingStore>.Instance);
        await viewing.LoadAsync(Ct);
        await viewing.SavePositionAsync(Viewer.SignedOut, context.Session.Id, 12);
        var admin = new RecordingAdmin(
            context.Library,
            context.Store,
            viewing,
            new ExportLeaseRegistry(),
            new TestStorageMonitor(),
            Options.Create(new StorageOptions { RecordingsRoot = context.Root }),
            NullLogger<RecordingAdmin>.Instance);
        context.Records.WritesFailing = true;

        await Assert.ThrowsAnyAsync<DbException>(() =>
            admin.DeleteAsync(context.Session.Id, Admin, Ct));
        await viewing.FlushAsync(Ct);

        Assert.Equal(12, viewing.ResumePosition(Viewer.SignedOut, context.Session.Id));
        await using RecordStoreDbContext db = context.RecordStore.Contexts.CreateDbContext();
        Assert.Equal(12, Assert.Single(await db.ResumePositions.ToListAsync(Ct)).PositionSeconds);
    }

    [Fact]
    public async Task Delete_cascades_every_row_of_the_session()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        RecordingSummary summary = context.Library.Find(context.Session.Id)!;
        await context.Store.AppendViewerSampleAsync(
            context.Session, SessionStoreTestContext.StartedAt.AddSeconds(30), 9, Ct);
        var chat = new ChatTestRecords(context.Root);
        ChatLogStore chatStore = chat.CreateStore(new ChatOptions(), context.Clock);
        chatStore.OpenSession(summary, ChatSources.Anonymous);
        chatStore.Append(summary.Channel, new ChatSourceEvent.MessageEvent(new ChatMessage(
            "m1", summary.Channel, summary.StartedAt.AddSeconds(5).ToUnixTimeMilliseconds(),
            AtIsLocal: false, "42", "alice", "Alice", null, [], [], null, null, Action: false, "hi")));
        chatStore.CloseSession(summary.Id, finalize: true);
        await using (RecordStoreDbContext seeded = context.RecordStore.Contexts.CreateDbContext())
        {
            seeded.ResumePositions.Add(new ResumePositionRow
            {
                ViewerKey = Viewer.SignedOut.Key,
                SessionId = summary.Id,
                PositionSeconds = 12,
                UpdatedAt = context.Clock.GetUtcNow(),
            });
            seeded.SeenRecordings.Add(new SeenRecordingRow
            {
                ViewerKey = "1001",
                SessionId = summary.Id,
                SeenAt = context.Clock.GetUtcNow(),
            });
            seeded.CustomChapters.Add(new CustomChapterRow
            {
                SessionId = summary.Id,
                StartSeconds = 3,
                Title = "Custom",
                CreatedAt = context.Clock.GetUtcNow(),
            });
            await seeded.SaveChangesAsync(Ct);
        }

        Assert.All(await CountSessionRowsAsync(context, summary.Id), table => Assert.NotEqual(0, table.Value));

        await admin.DeleteAsync(context.Session.Id, Admin, Ct);

        Assert.All(await CountSessionRowsAsync(context, summary.Id), table => Assert.Equal(0, table.Value));
    }

    [Fact]
    public async Task Delete_keeps_finished_export_files()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        string exports = AppDataPaths.ExportsDirectory(context.Root);
        Directory.CreateDirectory(exports);
        string export = Path.Combine(exports, "export-1.mp4");
        await File.WriteAllTextAsync(export, "mp4", Ct);

        await admin.DeleteAsync(context.Session.Id, Admin, Ct);

        Assert.False(Directory.Exists(context.Directory));
        Assert.Equal("mp4", await File.ReadAllTextAsync(export, Ct));
    }

    [Fact]
    public async Task Delete_refuses_a_recording_that_is_still_being_captured()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        context.WritePart(
            1,
            PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 6));
        context.WriteSegment(1, 1, 10);
        await context.Store.OpenAsync(context.Session, context.Live, Ct);
        Assert.NotNull(context.Library.Find(context.Session.Id));

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            admin.DeleteAsync(context.Session.Id, Admin, Ct));

        // The user-facing wording is part of the contract: the store took over the check, not the message.
        Assert.Equal("That recording is still being captured.", refused.Message);
        Assert.True(Directory.Exists(context.Directory));
    }

    [Fact]
    public async Task Delete_waits_for_the_session_lock()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        SemaphoreSlim gate = context.Store.LockFor(context.Scope);

        await gate.WaitAsync();
        Task delete;
        try
        {
            delete = admin.DeleteAsync(context.Session.Id, Admin, Ct);
            Assert.False(delete.IsCompleted);
        }
        finally
        {
            gate.Release();
        }

        await delete.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(context.Library.Find(context.Session.Id));
    }

    [Fact]
    public async Task Delete_refuses_while_an_export_lease_is_held()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(
            context, out _, out _, out ExportLeaseRegistry leases);
        await SeedCompleteAsync(context);
        using (leases.Acquire(context.Session.Id))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                admin.DeleteAsync(context.Session.Id, Admin, Ct));
            Assert.True(Directory.Exists(context.Directory));
            Assert.NotNull(await context.Store.TryLoadAsync(context.Scope, Ct));
            Assert.NotNull(context.Library.Find(context.Session.Id));
        }
    }

    [Fact]
    public async Task Authorized_TryDelete_rejects_anonymous_returns_false_when_held_and_deletes_when_free()
    {
        using var context = new SessionStoreTestContext();
        IRecordingAdmin admin = CreateAdmin(
            context, out _, out _, out ExportLeaseRegistry leases);
        await SeedCompleteAsync(context);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            admin.TryDeleteAsync(context.Session.Id, Anonymous, Ct));
        Assert.NotNull(context.Library.Find(context.Session.Id));

        using (leases.Acquire(context.Session.Id))
        {
            Assert.False(await admin.TryDeleteAsync(context.Session.Id, Admin, Ct));
            Assert.NotNull(context.Library.Find(context.Session.Id));
            Assert.NotNull(await context.Store.TryLoadAsync(context.Scope, Ct));
            Assert.True(Directory.Exists(context.Directory));
        }

        Assert.True(await admin.TryDeleteAsync(context.Session.Id, Admin, Ct));
        Assert.Null(context.Library.Find(context.Session.Id));
        Assert.False(Directory.Exists(context.Directory));
    }

    [Fact]
    public async Task Delete_reports_an_unknown_recording()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            admin.DeleteAsync("20260101T000000Z_1", Admin, Ct));
    }

    [Fact]
    public async Task Delete_refuses_when_the_record_vanished_under_a_live_library_entry()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        // The library entry outlives the record here, which is what a delete racing a finalize or a
        // recovery prune looks like. 'No record' must not read as 'deleted': the folder would go
        // while nothing authorized it.
        await context.Store.DeleteRecordAsync(context.Scope, Ct);

        KeyNotFoundException error = await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            admin.TryDeleteAsync(context.Session.Id, Admin, Ct));

        Assert.Equal("That recording was already deleted.", error.Message);
        Assert.NotNull(context.Library.Find(context.Session.Id));
        Assert.True(Directory.Exists(context.Directory));
    }

    [Fact]
    public void Lease_registry_makes_delete_and_export_start_mutually_exclusive()
    {
        var leases = new ExportLeaseRegistry();

        IDisposable? held = leases.TryBeginDelete("recording");
        Assert.NotNull(held);
        using (held)
            Assert.Throws<InvalidOperationException>(() => leases.Acquire("recording"));

        using (leases.Acquire("recording"))
            Assert.Null(leases.TryBeginDelete("recording"));
    }

    [Fact]
    public async Task The_delete_core_deletes_without_a_user_and_keeps_every_cleanup_step()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(
            context, out TestStorageMonitor storage, out TestViewingStore viewing, out _);
        await SeedCompleteAsync(context);
        await viewing.SavePositionAsync(Viewer.SignedOut, context.Session.Id, 1);

        Assert.True(await ((IRecordingDeleter)admin).TryDeleteAsync(context.Session.Id, Ct));

        Assert.Null(context.Library.Find(context.Session.Id));
        Assert.False(Directory.Exists(context.Directory));
        Assert.Contains(context.Session.Id, viewing.Forgotten);
        Assert.Equal(1, storage.Refreshes);
    }

    [Fact]
    public async Task The_delete_core_declines_while_an_export_lease_is_held_and_deletes_once_it_is_released()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out ExportLeaseRegistry leases);
        await SeedCompleteAsync(context);
        var deleter = (IRecordingDeleter)admin;

        IDisposable held = leases.Acquire(context.Session.Id);
        Assert.False(await deleter.TryDeleteAsync(context.Session.Id, Ct));
        Assert.NotNull(context.Library.Find(context.Session.Id));

        held.Dispose();
        Assert.True(await deleter.TryDeleteAsync(context.Session.Id, Ct));
        Assert.Null(context.Library.Find(context.Session.Id));
    }

    [Fact]
    public async Task Delete_refuses_a_recording_whose_address_names_another_channel()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        // A library entry that disagrees with the record about the channel, so the two addresses
        // describe different sessions and the store cannot tell which one was meant.
        context.Library.Upsert(
            context.Library.Find(context.Session.Id)! with { Channel = "beta" });

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            admin.DeleteAsync(context.Session.Id, Admin, Ct));

        Assert.Equal("That recording cannot be deleted.", refused.Message);
        Assert.True(Directory.Exists(context.Directory));
        Assert.NotNull(context.Library.Find(context.Session.Id));
    }

    [Fact]
    public async Task The_delete_core_declines_when_the_recording_is_no_longer_eligible_under_the_lock()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        var deleter = (IRecordingDeleter)admin;
        await admin.SetKeptAsync(context.Session.Id, true, Admin, Ct);

        Assert.False(await deleter.TryDeleteAsync(context.Session.Id, Ct, record => !record.IsKept));
        Assert.NotNull(context.Library.Find(context.Session.Id));
        Assert.True(Directory.Exists(context.Directory));

        Assert.True(await deleter.TryDeleteAsync(context.Session.Id, Ct));
    }

    [Fact]
    public async Task The_eligibility_check_sees_the_stored_kept_flag_even_when_the_library_entry_lags()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        // A keep that reached the record store but whose library refresh failed.
        await using (RecordStoreDbContext db = context.RecordStore.Contexts.CreateDbContext())
        {
            await db.Sessions.Where(row => row.Id == context.Session.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.IsKept, true), Ct);
        }

        Assert.False(context.Library.Find(context.Session.Id)!.IsKept);
        Assert.False(await ((IRecordingDeleter)admin).TryDeleteAsync(
            context.Session.Id, Ct, record => !record.IsKept));
        Assert.NotNull(context.Library.Find(context.Session.Id));
        Assert.True(Directory.Exists(context.Directory));
    }

    [Fact]
    public async Task Keep_requires_an_authenticated_admin()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            admin.SetKeptAsync(context.Session.Id, true, Anonymous, Ct));

        Assert.False(context.Library.Find(context.Session.Id)!.IsKept);
    }

    [Fact]
    public async Task Keep_and_unkeep_update_the_library_once_each_and_a_no_op_announces_nothing()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        int changes = 0;
        context.Library.Changed += () => changes++;

        await admin.SetKeptAsync(context.Session.Id, true, Admin, Ct);
        Assert.True(context.Library.Find(context.Session.Id)!.IsKept);
        await admin.SetKeptAsync(context.Session.Id, true, Admin, Ct);
        await admin.SetKeptAsync(context.Session.Id, false, Admin, Ct);

        Assert.False(context.Library.Find(context.Session.Id)!.IsKept);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task Keeping_an_unknown_recording_is_not_found()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            admin.SetKeptAsync("no-such-session", true, Admin, Ct));
    }

    [Fact]
    public async Task A_kept_flag_is_stored_with_the_record()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);

        await admin.SetKeptAsync(context.Session.Id, true, Admin, Ct);

        RecordingSummary? stored = await context.Store.SummarizeAsync(context.Scope, Ct);
        Assert.True(stored!.IsKept);
    }

    [Fact]
    public async Task An_open_session_can_be_kept_and_stays_kept_through_complete_reopen_and_complete_again()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        context.WritePart(
            1,
            PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 60));
        context.WriteSegment(1, 1, 10);
        await context.Store.OpenAsync(context.Session, context.Live, Ct);
        Assert.True(context.Library.Find(context.Session.Id)!.IsRecording);

        await admin.SetKeptAsync(context.Session.Id, true, Admin, Ct);
        Assert.True(context.Library.Find(context.Session.Id)!.IsKept);

        context.Clock.Advance(TimeSpan.FromMinutes(1));
        await context.Store.FinalizeAsync(context.Session, Ct);
        Assert.True(context.Library.Find(context.Session.Id)!.IsKept);

        await context.Store.ReopenAsync(context.Session, Ct);
        Assert.True(context.Library.Find(context.Session.Id)!.IsKept);

        await context.Store.FinalizeAsync(context.Session, Ct);
        Assert.False(context.Library.Find(context.Session.Id)!.IsRecording);
        Assert.True(context.Library.Find(context.Session.Id)!.IsKept);
        Assert.True((await context.Store.SummarizeAsync(context.Scope, Ct))!.IsKept);
    }

    [Fact]
    public async Task A_kept_recording_can_still_be_deleted()
    {
        using var context = new SessionStoreTestContext();
        RecordingAdmin admin = CreateAdmin(context, out _, out _, out _);
        await SeedCompleteAsync(context);
        await admin.SetKeptAsync(context.Session.Id, true, Admin, Ct);

        await admin.DeleteAsync(context.Session.Id, Admin, Ct);

        Assert.Null(context.Library.Find(context.Session.Id));
        Assert.False(Directory.Exists(context.Directory));
    }

    private static RecordingAdmin CreateAdmin(
        SessionStoreTestContext context,
        out TestStorageMonitor storage,
        out TestViewingStore viewing,
        out ExportLeaseRegistry leases,
        ILogger<RecordingAdmin>? logger = null)
    {
        storage = new TestStorageMonitor();
        viewing = new TestViewingStore();
        leases = new ExportLeaseRegistry();
        var options = Options.Create(new StorageOptions { RecordingsRoot = context.Root });
        return new RecordingAdmin(
            context.Library,
            context.Store,
            viewing,
            leases,
            storage,
            options,
            logger ?? NullLogger<RecordingAdmin>.Instance);
    }

    private static async Task SeedCompleteAsync(SessionStoreTestContext context)
    {
        context.WritePart(
            1,
            PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 60));
        context.WriteSegment(1, 1, 10);
        await context.Store.OpenAsync(context.Session, context.Live, Ct);
        context.Clock.Advance(TimeSpan.FromMinutes(1));
        await context.Store.FinalizeAsync(context.Session, Ct);
        Assert.NotNull(context.Library.Find(context.Session.Id));
    }

    /// <summary>The session's row count in every table a delete must clear, by table.</summary>
    private static async Task<Dictionary<string, int>> CountSessionRowsAsync(
        SessionStoreTestContext context, string id)
    {
        await using RecordStoreDbContext db = context.RecordStore.Contexts.CreateDbContext();
        return new Dictionary<string, int>
        {
            ["Sessions"] = await db.Sessions.CountAsync(row => row.Id == id, Ct),
            ["SessionMetadataChanges"] = await db.SessionMetadataChanges.CountAsync(row => row.SessionId == id, Ct),
            ["ChatSessions"] = await db.ChatSessions.CountAsync(row => row.SessionId == id, Ct),
            ["ChatMessages"] = await db.ChatMessages.CountAsync(row => row.SessionId == id, Ct),
            ["ViewerSamples"] = await db.ViewerSamples.CountAsync(row => row.SessionId == id, Ct),
            ["ResumePositions"] = await db.ResumePositions.CountAsync(row => row.SessionId == id, Ct),
            ["SeenRecordings"] = await db.SeenRecordings.CountAsync(row => row.SessionId == id, Ct),
            ["CustomChapters"] = await db.CustomChapters.CountAsync(row => row.SessionId == id, Ct),
        };
    }

    private static ClaimsPrincipal Admin =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "test"));

    private static ClaimsPrincipal Anonymous => new(new ClaimsIdentity());

    private sealed class TestStorageMonitor : IStorageMonitor
    {
        public int Refreshes { get; private set; }

        public StorageView Current => new(0, 0);

        public event Action? Changed;

        public void Refresh()
        {
            Refreshes++;
            Changed?.Invoke();
        }
    }
}
