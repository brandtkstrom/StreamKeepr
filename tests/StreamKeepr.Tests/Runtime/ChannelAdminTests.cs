using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Configuration;
using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Media;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Runtime;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Tests.Hosting;
using StreamKeepr.Tests.Records;
using StreamKeepr.Tests.Storage;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Runtime;

public sealed class ChannelAdminTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);
    private static readonly ClaimsPrincipal Admin = new(
        new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "test"));
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    [Fact]
    public async Task Rejects_unauthorized_or_invalid_calls_before_touching_dependencies()
    {
        var events = new List<string>();
        var library = new RecordingLibrary(TimeProvider.System, NullLogger<RecordingLibrary>.Instance);
        var control = new FakeControl(events);
        var recordings = new FakeRecordingAdmin(events);
        var exports = new FakeExports(events);
        var admin = new ChannelAdmin(
            control, library, recordings, exports, new FakeTimeProvider(Now), NullLogger<ChannelAdmin>.Instance);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => admin.RemoveAsync("ann", deleteRecordings: true, Anonymous, CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => admin.RemoveAsync("ann", deleteRecordings: false, Anonymous, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => admin.RemoveAsync(" ", deleteRecordings: false, Admin, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => admin.RemoveAsync("ann", deleteRecordings: false, null!, CancellationToken.None));

        Assert.Empty(events);
    }

    [Fact]
    public async Task Removing_without_deletion_removes_channel_and_returns_zero_counts()
    {
        var events = new List<string>();
        var library = new RecordingLibrary(TimeProvider.System, NullLogger<RecordingLibrary>.Instance);
        library.Upsert(Complete("a1", "ann"));
        var admin = new ChannelAdmin(
            new FakeControl(events),
            library,
            new FakeRecordingAdmin(events),
            new FakeExports(events),
            new FakeTimeProvider(Now),
            NullLogger<ChannelAdmin>.Instance);

        ChannelRemovalResult result = await admin.RemoveAsync("ann", deleteRecordings: false, Admin, CancellationToken.None);

        Assert.Equal(new ChannelRemovalResult(0, 0), result);
        Assert.Equal(["remove:ann"], events);
    }

    [Fact]
    public async Task Removing_with_deletion_removes_channel_first_cancels_active_exports_and_deletes_only_owned_recordings()
    {
        var events = new List<string>();
        var logs = new ListLoggerProvider();
        using ILoggerFactory loggers = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var library = new RecordingLibrary(TimeProvider.System, NullLogger<RecordingLibrary>.Instance);
        library.Upsert(Complete("a1", "ann", kept: true));
        library.Upsert(Complete("a2", "ann"));
        library.Upsert(Complete("b1", "bob"));
        var exports = new FakeExports(events);
        exports.Active["a2"] = new ExportJob("e1", "a2", ExportState.Running, 0.5, null, null);
        var admin = new ChannelAdmin(
            new FakeControl(events),
            library,
            new FakeRecordingAdmin(events),
            exports,
            new FakeTimeProvider(Now),
            loggers.CreateLogger<ChannelAdmin>());

        ChannelRemovalResult result = await admin.RemoveAsync("ann", deleteRecordings: true, Admin, CancellationToken.None);

        Assert.Equal(new ChannelRemovalResult(2, 0), result);
        Assert.Equal(["remove:ann", "delete:a1", "cancel:e1", "delete:a2"], events);
        Assert.Contains(logs.Entries, entry =>
            entry.Level == LogLevel.Information &&
            entry.Message.Contains("DeleteRecordings", StringComparison.Ordinal) &&
            entry.Message.Contains("ann", StringComparison.Ordinal) &&
            entry.Message.Contains("2 deleted", StringComparison.Ordinal) &&
            entry.Message.Contains("0 failed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(typeof(KeyNotFoundException))]
    [InlineData(typeof(InvalidOperationException))]
    public async Task Ignores_export_that_vanished_before_cancel(Type exceptionType)
    {
        var events = new List<string>();
        var library = new RecordingLibrary(TimeProvider.System, NullLogger<RecordingLibrary>.Instance);
        library.Upsert(Complete("a1", "ann"));
        var exports = new FakeExports(events)
        {
            CancelFailure = (Exception)Activator.CreateInstance(exceptionType, "gone")!,
        };
        exports.Active["a1"] = new ExportJob("e1", "a1", ExportState.Running, 0.5, null, null);
        var admin = new ChannelAdmin(
            new FakeControl(events),
            library,
            new FakeRecordingAdmin(events),
            exports,
            new FakeTimeProvider(Now),
            NullLogger<ChannelAdmin>.Instance);

        ChannelRemovalResult result = await admin.RemoveAsync("ann", deleteRecordings: true, Admin, CancellationToken.None);

        Assert.Equal(new ChannelRemovalResult(1, 0), result);
        Assert.Equal(["remove:ann", "delete:a1"], events);
    }

    [Fact]
    public async Task Failed_channel_removal_deletes_nothing_and_does_not_log_delete_summary()
    {
        var events = new List<string>();
        var logs = new ListLoggerProvider();
        using ILoggerFactory loggers = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var library = new RecordingLibrary(TimeProvider.System, NullLogger<RecordingLibrary>.Instance);
        library.Upsert(Complete("a1", "ann"));
        var control = new FakeControl(events) { RemoveFailure = new InvalidOperationException("stuck") };
        var admin = new ChannelAdmin(
            control,
            library,
            new FakeRecordingAdmin(events),
            new FakeExports(events),
            new FakeTimeProvider(Now),
            loggers.CreateLogger<ChannelAdmin>());

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => admin.RemoveAsync("ann", deleteRecordings: true, Admin, CancellationToken.None));

        Assert.DoesNotContain(events, e => e.StartsWith("delete:", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, entry => entry.Message.Contains("DeleteRecordings", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Counts_non_cancellation_delete_failure_and_deletes_remaining_recordings()
    {
        var events = new List<string>();
        var library = new RecordingLibrary(TimeProvider.System, NullLogger<RecordingLibrary>.Instance);
        library.Upsert(Complete("a1", "ann"));
        library.Upsert(Complete("a2", "ann"));
        var recordings = new FakeRecordingAdmin(events);
        recordings.Failures["a1"] = new IOException("locked");
        var admin = new ChannelAdmin(
            new FakeControl(events),
            library,
            recordings,
            new FakeExports(events),
            new FakeTimeProvider(Now),
            NullLogger<ChannelAdmin>.Instance);

        ChannelRemovalResult result = await admin.RemoveAsync("ann", deleteRecordings: true, Admin, CancellationToken.None);

        Assert.Equal(new ChannelRemovalResult(1, 1), result);
        Assert.Contains("delete:a2", events);
    }

    [Fact]
    public async Task Retries_held_lease_until_released_and_counts_exhausted_retries_as_failed()
    {
        var clock = new FakeTimeProvider(Now);
        var events = new List<string>();
        var library = new RecordingLibrary(clock, NullLogger<RecordingLibrary>.Instance);
        library.Upsert(Complete("a1", "ann"));
        library.Upsert(Complete("a2", "ann"));
        var recordings = new FakeRecordingAdmin(events);
        recordings.HeldAttempts["a1"] = 3;
        recordings.HeldAttempts["a2"] = int.MaxValue;
        var admin = new ChannelAdmin(
            new FakeControl(events),
            library,
            recordings,
            new FakeExports(events),
            clock,
            NullLogger<ChannelAdmin>.Instance);

        Task<ChannelRemovalResult> removal = admin.RemoveAsync("ann", deleteRecordings: true, Admin, CancellationToken.None);
        while (!removal.IsCompleted)
        {
            clock.Advance(ChannelAdmin.DeleteRetryDelay);
            await Task.Yield();
        }

        Assert.Equal(new ChannelRemovalResult(1, 1), await removal);
        Assert.Equal(4, recordings.Attempts["a1"]);
        Assert.Equal(ChannelAdmin.DeleteAttempts, recordings.Attempts["a2"]);
    }

    [Fact]
    public async Task Propagates_cancellation_during_retry_wait()
    {
        var clock = new FakeTimeProvider(Now);
        var events = new List<string>();
        var library = new RecordingLibrary(clock, NullLogger<RecordingLibrary>.Instance);
        library.Upsert(Complete("a1", "ann"));
        var recordings = new FakeRecordingAdmin(events);
        recordings.HeldAttempts["a1"] = int.MaxValue;
        var admin = new ChannelAdmin(
            new FakeControl(events),
            library,
            recordings,
            new FakeExports(events),
            clock,
            NullLogger<ChannelAdmin>.Instance);

        using var cts = new CancellationTokenSource();
        Task<ChannelRemovalResult> removal = admin.RemoveAsync("ann", deleteRecordings: true, Admin, cts.Token);
        await Task.Yield();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => removal);
    }

    [Fact]
    public async Task Removing_kept_channel_with_deletion_keeps_surviving_held_recording_individually_kept()
    {
        const string channel = "ann";
        using var context = new SessionStoreTestContext();
        ChannelStore channels = await context.RecordStore.LoadChannelStoreAsync(context.Library, channel);
        await channels.SetKeptAsync(channel, kept: true, CancellationToken.None);

        Session deletable = await SeedCompleteSessionAsync(context, channel, "101");
        Session held = await SeedCompleteSessionAsync(context, channel, "102");
        Assert.False(context.Library.Find(held.Id)!.IsKept);

        var leases = new ExportLeaseRegistry();
        using IDisposable exportLease = leases.Acquire(held.Id);

        var recordingAdmin = new RecordingAdmin(
            context.Library,
            context.Store,
            new NullProgressStore(),
            leases,
            new NullStorageMonitor(),
            Options.Create(new StorageOptions { RecordingsRoot = context.Root }),
            NullLogger<RecordingAdmin>.Instance);

        var clock = new FakeTimeProvider(Now);
        var channelAdmin = new ChannelAdmin(
            new StoreRemovingControl(channels),
            context.Library,
            recordingAdmin,
            new FakeExports([]),
            clock,
            NullLogger<ChannelAdmin>.Instance);

        Task<ChannelRemovalResult> removal =
            channelAdmin.RemoveAsync(channel, deleteRecordings: true, Admin, CancellationToken.None);
        while (!removal.IsCompleted)
        {
            clock.Advance(ChannelAdmin.DeleteRetryDelay);
            await Task.Yield();
        }

        Assert.Equal(new ChannelRemovalResult(1, 1), await removal);
        Assert.False(channels.IsKept(channel));
        Assert.Null(context.Library.Find(deletable.Id));

        // The recording that could not be deleted stays individually Kept in memory and SQLite (ADR-0018).
        RecordingSummary survivor = Assert.IsType<RecordingSummary>(context.Library.Find(held.Id));
        Assert.True(survivor.IsKept);
        await using RecordStoreDbContext db = await context.RecordStore.Contexts.CreateDbContextAsync();
        SessionRow storedSurvivor = await db.Sessions.AsNoTracking().SingleAsync(row => row.Id == held.Id);
        Assert.True(storedSurvivor.IsKept);
    }

    private static async Task<Session> SeedCompleteSessionAsync(
        SessionStoreTestContext context, string channel, string streamId)
    {
        LiveStream live = context.Live with { StreamId = streamId };
        Session session = Session.For(live, channel, context.Root);
        Directory.CreateDirectory(session.Directory);
        string playlist = PlaylistTestData.Playlist(
            2,
            "init_001.mp4",
            [PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 6)]);
        await File.WriteAllTextAsync(Path.Combine(session.Directory, PartFiles.Playlist(1)), playlist);
        await File.WriteAllBytesAsync(Path.Combine(session.Directory, "p001_00001.m4s"), new byte[10]);
        await context.Store.OpenAsync(session, live, CancellationToken.None);
        await context.Store.FinalizeAsync(session, CancellationToken.None);
        return session;
    }

    private static RecordingSummary Complete(string id, string login, bool kept = false) =>
        new(id, login, "Title", "Game", Now.AddHours(-3), Now.AddHours(-2), IsRecording: false,
            DurationSeconds: 60, SizeBytes: 1, PartCount: 1, SegmentCount: 1,
            HasThumbnail: false, Chapters: [], IsKept: kept);

    private sealed class StoreRemovingControl(ChannelStore channels) : IChannelControl
    {
        public Task AddChannelAsync(string login, CancellationToken ct) => throw new NotSupportedException();
        public Task RemoveChannelAsync(string login, CancellationToken ct) => channels.RemoveAsync(login, ct);
        public Task StopRecordingAsync(string login, CancellationToken ct) => throw new NotSupportedException();
        public Task ResumeRecordingAsync(string login, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class FakeControl(List<string> events) : IChannelControl
    {
        public Exception? RemoveFailure { get; set; }
        public Task AddChannelAsync(string login, CancellationToken ct) => throw new NotSupportedException();
        public Task StopRecordingAsync(string login, CancellationToken ct) => throw new NotSupportedException();
        public Task ResumeRecordingAsync(string login, CancellationToken ct) => throw new NotSupportedException();

        public Task RemoveChannelAsync(string login, CancellationToken ct)
        {
            events.Add($"remove:{login}");
            return RemoveFailure is null ? Task.CompletedTask : Task.FromException(RemoveFailure);
        }
    }

    private sealed class FakeRecordingAdmin(List<string> events) : IRecordingAdmin
    {
        public Dictionary<string, Exception> Failures { get; } = [];
        public Dictionary<string, int> HeldAttempts { get; } = [];
        public Dictionary<string, int> Attempts { get; } = [];

        public Task DeleteAsync(string recordingId, ClaimsPrincipal user, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task SetKeptAsync(string recordingId, bool kept, ClaimsPrincipal user, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Chapter> AddChapterAsync(
            string recordingId, double positionSeconds, string title, ClaimsPrincipal user, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task RenameChapterAsync(
            string recordingId, long chapterId, string title, ClaimsPrincipal user, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task DeleteChapterAsync(string recordingId, long chapterId, ClaimsPrincipal user, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> TryDeleteAsync(string recordingId, ClaimsPrincipal user, CancellationToken ct)
        {
            Attempts[recordingId] = Attempts.GetValueOrDefault(recordingId) + 1;
            if (Failures.TryGetValue(recordingId, out Exception? failure))
                return Task.FromException<bool>(failure);
            if (HeldAttempts.TryGetValue(recordingId, out int held) && held > 0)
            {
                HeldAttempts[recordingId] = held == int.MaxValue ? held : held - 1;
                return Task.FromResult(false);
            }

            events.Add($"delete:{recordingId}");
            return Task.FromResult(true);
        }
    }

    private sealed class FakeExports(List<string> events) : IExportService
    {
        public Dictionary<string, ExportJob> Active { get; } = [];
        public Exception? CancelFailure { get; set; }
        public event Action? Changed { add { } remove { } }
        public ExportJob Start(string recordingId, ClaimsPrincipal user, CancellationToken ct) =>
            throw new NotSupportedException();
        public ExportJob? Find(string exportId) => null;
        public ExportJob? FindByRecording(string recordingId) => Active.GetValueOrDefault(recordingId);
        public string? FilePath(string exportId) => null;

        public void Cancel(string exportId, ClaimsPrincipal user)
        {
            if (CancelFailure is not null)
                throw CancelFailure;
            events.Add($"cancel:{exportId}");
        }
    }

    private sealed class NullProgressStore : IProgressStore
    {
        public event Action? Changed { add { } remove { } }
        public double? Get(string recordingId) => null;
        public Task SetAsync(string recordingId, double positionSeconds, CancellationToken ct) => Task.CompletedTask;
        public Task ClearAsync(string recordingId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NullStorageMonitor : IStorageMonitor
    {
        public event Action? Changed { add { } remove { } }
        public StorageView Current => new(1, 2);
        public void Refresh() { }
    }
}
