using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Hosting;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Tests.Hosting;
using StreamKeepr.Tests.Records;

namespace StreamKeepr.Tests.Storage;

public sealed class ViewingStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
    private static readonly Viewer Someone = Viewer.Person("1001");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly TestRecordStore _records = new();
    private readonly FailableRecordContexts _contexts;
    private readonly ListLoggerProvider _logs = new();
    private readonly ILoggerFactory _loggers;
    private readonly FakeTimeProvider _clock = new(Now);
    private readonly RecordingLibrary _library = new(new FakeTimeProvider(), NullLogger<RecordingLibrary>.Instance);

    public ViewingStoreTests()
    {
        // The first start creates the database the tests record sessions into.
        _records.StartAsync().GetAwaiter().GetResult();
        _contexts = new FailableRecordContexts(_records.Contexts, _records.DatabasePath);
        _loggers = LoggerFactory.Create(builder => builder.AddProvider(_logs));
    }

    [Fact]
    public async Task Set_is_readable_at_once_and_clamped_to_the_duration()
    {
        Add(Finished("r1", durationSeconds: 600));
        using ViewingStore store = await CreateAsync();
        int changes = 0;
        store.Changed += () => changes++;

        await store.SavePositionAsync(Someone, "r1", 125.5);
        Assert.Equal(125.5, store.ResumePosition(Someone, "r1"));

        await store.SavePositionAsync(Someone, "r1", -3);
        Assert.Equal(0, store.ResumePosition(Someone, "r1"));
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task Set_and_clear_are_written_through_to_the_record_store()
    {
        Add(Finished("r1", durationSeconds: 600));
        using ViewingStore store = await CreateAsync();

        await store.SavePositionAsync(Someone, "r1", 42);
        Assert.Equal(new Dictionary<string, double> { ["r1"] = 42 }, await StoredAsync());
        ResumePositionRow row = await SingleRowAsync();
        Assert.Equal(Now, row.UpdatedAt);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await store.SavePositionAsync(Someone, "r1", 100);
        row = await SingleRowAsync();
        Assert.Equal(100, row.PositionSeconds);
        Assert.Equal(Now.AddMinutes(1), row.UpdatedAt);

        await store.ClearPositionAsync(Someone, "r1");
        Assert.Empty(await StoredAsync());
    }

    [Fact]
    public async Task Positions_survive_a_restart()
    {
        Add(Finished("r1", durationSeconds: 600));
        Add(Finished("r2", durationSeconds: 600));
        using (ViewingStore store = await CreateAsync())
        {
            await store.SavePositionAsync(Someone, "r1", 42);
            await store.SavePositionAsync(Someone, "r2", 50);
            await store.ClearPositionAsync(Someone, "r2");
        }

        using ViewingStore restarted = await CreateAsync();

        Assert.Equal(42, restarted.ResumePosition(Someone, "r1"));
        Assert.Null(restarted.ResumePosition(Someone, "r2"));
    }

    [Fact]
    public async Task Load_reads_stored_rows_and_skips_invalid_ones()
    {
        Add(Finished("r1", durationSeconds: 600));
        Add(Finished("r2", durationSeconds: 600));
        Add(Finished("r3", durationSeconds: 600));
        await InsertRowAsync("r1", 12.5);
        await InsertRowAsync("r2", -1);
        await InsertRowAsync("r3", double.PositiveInfinity);

        using ViewingStore store = await CreateAsync();

        Assert.Equal(12.5, store.ResumePosition(Someone, "r1"));
        Assert.Null(store.ResumePosition(Someone, "r2"));
        Assert.Null(store.ResumePosition(Someone, "r3"));
    }

    [Fact]
    public async Task Load_requires_a_prepared_record_store()
    {
        using var store = new ViewingStore(
            _library, _contexts, new RecordStoreState(), _clock, NullLogger<ViewingStore>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.LoadAsync(Ct));
    }

    [Fact]
    public async Task Positions_within_thirty_seconds_of_the_end_drop_the_entry()
    {
        Add(Finished("r1", durationSeconds: 600));
        using ViewingStore store = await CreateAsync();
        await store.SavePositionAsync(Someone, "r1", 100);

        await store.SavePositionAsync(Someone, "r1", 571);
        Assert.Null(store.ResumePosition(Someone, "r1"));
        Assert.Empty(await StoredAsync());

        await store.SavePositionAsync(Someone, "r1", 900);
        Assert.Null(store.ResumePosition(Someone, "r1"));
        Assert.Empty(await StoredAsync());
    }

    [Fact]
    public async Task Unknown_recordings_are_ignored()
    {
        using ViewingStore store = await CreateAsync();
        int changes = 0;
        store.Changed += () => changes++;

        await store.SavePositionAsync(Someone, "missing", 10);

        Assert.Null(store.ResumePosition(Someone, "missing"));
        Assert.Equal(0, changes);
        Assert.Empty(await StoredAsync());
    }

    [Fact]
    public async Task Live_recordings_keep_positions_near_and_past_the_known_end()
    {
        // While recording the live edge sits inside the 30 s margin, and the library's
        // duration trails the player's, so neither the margin nor the upper clamp applies.
        Add(Finished("live", durationSeconds: 600, recording: true));
        using ViewingStore store = await CreateAsync();

        await store.SavePositionAsync(Someone, "live", 590);
        Assert.Equal(590, store.ResumePosition(Someone, "live"));

        await store.SavePositionAsync(Someone, "live", 612);
        Assert.Equal(612, store.ResumePosition(Someone, "live"));
        Assert.Equal(new Dictionary<string, double> { ["live"] = 612 }, await StoredAsync());

        await store.SavePositionAsync(Someone, "live", -3);
        Assert.Equal(0, store.ResumePosition(Someone, "live"));
    }

    [Fact]
    public async Task Live_recordings_without_a_known_duration_keep_positions()
    {
        Add(Finished("live", durationSeconds: null, recording: true));
        using ViewingStore store = await CreateAsync();

        await store.SavePositionAsync(Someone, "live", 10);

        Assert.Equal(10, store.ResumePosition(Someone, "live"));
    }

    [Fact]
    public async Task A_capture_finishing_drops_positions_within_thirty_seconds_of_its_final_end()
    {
        Add(Finished("near", durationSeconds: 500, recording: true));
        Add(Finished("edge", durationSeconds: 500, recording: true));
        Add(Finished("kept", durationSeconds: 500, recording: true));
        _library.MarkLoaded();
        using ViewingStore store = await CreateAsync();
        await store.SavePositionAsync(Someone, "near", 590);
        await store.SavePositionAsync(Someone, "edge", 570);
        await store.SavePositionAsync(Someone, "kept", 569.5);
        int changes = 0;
        store.Changed += () => changes++;

        _library.Upsert(Finished("near", durationSeconds: 600));
        _library.Upsert(Finished("edge", durationSeconds: 600));
        _library.Upsert(Finished("kept", durationSeconds: 600));

        Assert.Null(store.ResumePosition(Someone, "near"));
        Assert.Null(store.ResumePosition(Someone, "edge"));
        Assert.Equal(569.5, store.ResumePosition(Someone, "kept"));
        Assert.Equal(2, changes);
        await store.FlushAsync(Ct);
        Assert.Equal(new Dictionary<string, double> { ["kept"] = 569.5 }, await StoredAsync());
    }

    [Fact]
    public async Task A_capture_still_recording_keeps_positions_near_its_current_end()
    {
        Add(Finished("live", durationSeconds: 600, recording: true));
        _library.MarkLoaded();
        using ViewingStore store = await CreateAsync();
        await store.SavePositionAsync(Someone, "live", 590);

        _library.Upsert(Finished("live", durationSeconds: 610, recording: true));

        Assert.Equal(590, store.ResumePosition(Someone, "live"));
    }

    [Fact]
    public async Task A_stored_position_near_the_end_of_a_session_recovered_as_finished_is_dropped_at_startup()
    {
        Add(Finished("near", durationSeconds: 600));
        Add(Finished("kept", durationSeconds: 600));
        await InsertRowAsync("near", 590);
        await InsertRowAsync("kept", 100);
        _library.MarkLoaded();

        using ViewingStore store = await CreateAsync();

        Assert.Null(store.ResumePosition(Someone, "near"));
        Assert.Equal(100, store.ResumePosition(Someone, "kept"));
        await store.FlushAsync(Ct);
        Assert.Equal(new Dictionary<string, double> { ["kept"] = 100 }, await StoredAsync());
    }

    [Fact]
    public async Task Clear_and_library_removal_drop_the_entry()
    {
        Add(Finished("r1", durationSeconds: 600));
        Add(Finished("r2", durationSeconds: 600));
        _library.MarkLoaded();
        using ViewingStore store = await CreateAsync();
        await store.SavePositionAsync(Someone, "r1", 50);
        await store.SavePositionAsync(Someone, "r2", 60);

        await store.ClearPositionAsync(Someone, "r1");
        _library.Remove("r2");

        Assert.Null(store.ResumePosition(Someone, "r1"));
        Assert.Null(store.ResumePosition(Someone, "r2"));
        await store.FlushAsync(Ct);
        Assert.Empty(await StoredAsync());
    }

    [Fact]
    public async Task Deleting_the_session_record_cascades_its_resume_position()
    {
        Add(Finished("r1", durationSeconds: 600));
        Add(Finished("r2", durationSeconds: 600));
        using ViewingStore store = await CreateAsync();
        await store.SavePositionAsync(Someone, "r1", 50);
        await store.SavePositionAsync(Someone, "r2", 60);

        await using (RecordStoreDbContext db = _records.Contexts.CreateDbContext())
            await db.Sessions.Where(session => session.Id == "r1").ExecuteDeleteAsync(Ct);

        Assert.Equal(new Dictionary<string, double> { ["r2"] = 60 }, await StoredAsync());
    }

    [Fact]
    public async Task A_failed_write_logs_and_keeps_the_position_in_memory()
    {
        Add(Finished("r1", durationSeconds: 600));
        using ViewingStore store = await CreateAsync();
        await store.SavePositionAsync(Someone, "r1", 10);
        _contexts.WritesFailing = true;

        await store.SavePositionAsync(Someone, "r1", 20);
        await store.ClearPositionAsync(Someone, "r1");
        await store.SavePositionAsync(Someone, "r1", 30);

        Assert.Equal(30, store.ResumePosition(Someone, "r1"));
        Assert.Equal(
            3,
            _logs.Entries.Count(entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("Could not save viewing state", StringComparison.Ordinal)));

        _contexts.WritesFailing = false;
        Assert.Equal(new Dictionary<string, double> { ["r1"] = 10 }, await StoredAsync());
        await store.SavePositionAsync(Someone, "r1", 40);
        Assert.Equal(new Dictionary<string, double> { ["r1"] = 40 }, await StoredAsync());
    }

    [Fact]
    public async Task An_unreadable_record_store_starts_empty_with_a_warning()
    {
        Add(Finished("r1", durationSeconds: 600));
        await InsertRowAsync("r1", 12);
        _contexts.Failing = true;

        using ViewingStore store = await CreateAsync();

        Assert.Null(store.ResumePosition(Someone, "r1"));
        Assert.Contains(
            _logs.Entries,
            entry => entry.Level == LogLevel.Warning
                && entry.Message.Contains("stored viewing state", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_legacy_progress_file_is_neither_read_nor_written()
    {
        string legacy = Path.Combine(
            AppDataPaths.AppDataDirectory(_records.RecordingsRoot), LegacyAppDataFiles.Progress);
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        await File.WriteAllTextAsync(legacy, """{"r1":77}""", Ct);
        Add(Finished("r1", durationSeconds: 600));
        Add(Finished("r2", durationSeconds: 600));

        using ViewingStore store = await CreateAsync();
        Assert.Null(store.ResumePosition(Someone, "r1"));

        await store.SavePositionAsync(Someone, "r2", 20);
        await store.FlushAsync(Ct);
        await ((IHostedService)store).StopAsync(Ct);

        Assert.Equal("""{"r1":77}""", await File.ReadAllTextAsync(legacy, Ct));
        Assert.Equal(
            [LegacyAppDataFiles.Progress],
            Directory.GetFiles(Path.GetDirectoryName(legacy)!).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Each_viewer_has_their_own_positions_and_seen_recordings()
    {
        Add(Finished("r1", durationSeconds: 600));
        Viewer other = Viewer.Person("2002");
        using (ViewingStore store = await CreateAsync())
        {
            await store.SavePositionAsync(Someone, "r1", 100);
            await store.SavePositionAsync(Viewer.SignedOut, "r1", 200);
            await store.SetSeenAsync(other, "r1", seen: true);
        }

        using ViewingStore restarted = await CreateAsync();

        Assert.Equal((100d, false), StateOf(restarted, Someone, "r1"));
        Assert.Equal((200d, false), StateOf(restarted, Viewer.SignedOut, "r1"));
        Assert.Equal((null, true), StateOf(restarted, other, "r1"));
    }

    [Theory]
    [InlineData(569.9, false)]
    [InlineData(570, true)]
    [InlineData(900, true)]
    public async Task Getting_within_thirty_seconds_of_the_end_makes_it_seen_for_that_viewer_only(
        double position, bool seen)
    {
        Add(Finished("r1", durationSeconds: 600));
        using ViewingStore store = await CreateAsync();

        await store.SavePositionAsync(Someone, "r1", position);

        Assert.Equal(seen, store.IsSeen(Someone, "r1"));
        Assert.False(store.IsSeen(Viewer.SignedOut, "r1"));
    }

    [Fact]
    public async Task Opening_a_recording_shorter_than_the_margin_does_not_make_it_seen()
    {
        Add(Finished("short", durationSeconds: 20));
        using ViewingStore store = await CreateAsync();

        await store.SavePositionAsync(Someone, "short", 0);
        Assert.False(store.IsSeen(Someone, "short"));

        await store.SavePositionAsync(Someone, "short", 1);
        Assert.True(store.IsSeen(Someone, "short"));
    }

    [Fact]
    public async Task Only_the_end_marks_a_recording_seen_not_a_cleared_position()
    {
        Add(Finished("r1", durationSeconds: 600));
        using ViewingStore store = await CreateAsync();
        await store.SavePositionAsync(Someone, "r1", 100);

        await store.ClearPositionAsync(Someone, "r1");
        Assert.Equal((null, false), StateOf(store, Someone, "r1"));

        await store.ReachedEndAsync(Someone, "r1", 600);
        Assert.Equal((null, true), StateOf(store, Someone, "r1"));
    }

    [Fact]
    public async Task The_end_of_an_open_session_counts_once_the_capture_finishes_there()
    {
        Add(Finished("done", durationSeconds: 500, recording: true));
        Add(Finished("continued", durationSeconds: 500, recording: true));
        _library.MarkLoaded();
        using ViewingStore store = await CreateAsync();

        await store.ReachedEndAsync(Someone, "done", 595);
        await store.ReachedEndAsync(Someone, "continued", 595);
        Assert.False(store.IsSeen(Someone, "done"));

        _library.Upsert(Finished("done", durationSeconds: 600));
        _library.Upsert(Finished("continued", durationSeconds: 2000));

        Assert.Equal((null, true), StateOf(store, Someone, "done"));
        Assert.Equal((595d, false), StateOf(store, Someone, "continued"));
    }

    [Fact]
    public async Task Marking_by_hand_drops_the_position_and_unmarking_leaves_a_new_one()
    {
        Add(Finished("r1", durationSeconds: 600));
        using ViewingStore store = await CreateAsync();
        await store.SavePositionAsync(Someone, "r1", 100);

        await store.SetSeenAsync(Someone, "r1", seen: true);
        Assert.Equal((null, true), StateOf(store, Someone, "r1"));

        // Rewatching stores a position and stays seen.
        await store.SavePositionAsync(Someone, "r1", 50);
        Assert.Equal((50d, true), StateOf(store, Someone, "r1"));

        await store.SetSeenAsync(Someone, "r1", seen: false);
        Assert.Equal((50d, false), StateOf(store, Someone, "r1"));
    }

    [Fact]
    public async Task A_reopened_session_becomes_unseen_for_everyone_and_keeps_positions()
    {
        Add(Finished("r1", durationSeconds: 600));
        Add(Finished("r2", durationSeconds: 600));
        _library.MarkLoaded();
        using (ViewingStore store = await CreateAsync())
        {
            await store.SetSeenAsync(Someone, "r1", seen: true);
            await store.SetSeenAsync(Viewer.SignedOut, "r1", seen: true);
            await store.SetSeenAsync(Someone, "r2", seen: true);
            await store.SavePositionAsync(Someone, "r1", 50);

            _library.Upsert(Finished("r1", durationSeconds: 600, recording: true));

            Assert.Equal((50d, false), StateOf(store, Someone, "r1"));
            Assert.False(store.IsSeen(Viewer.SignedOut, "r1"));
            Assert.True(store.IsSeen(Someone, "r2"));

            // Marked by hand while open: later updates of the same open session leave it alone.
            await store.SetSeenAsync(Someone, "r1", seen: true);
            _library.Upsert(Finished("r1", durationSeconds: 700, recording: true));
            Assert.True(store.IsSeen(Someone, "r1"));
            await store.FlushAsync(Ct);
        }

        using ViewingStore restarted = await CreateAsync();
        Assert.False(restarted.IsSeen(Viewer.SignedOut, "r1"));
        Assert.True(restarted.IsSeen(Someone, "r1"));
    }

    [Fact]
    public async Task Forgetting_a_recording_drops_it_for_every_viewer()
    {
        Add(Finished("r1", durationSeconds: 600));
        using ViewingStore store = await CreateAsync();
        await store.SavePositionAsync(Someone, "r1", 50);
        await store.SetSeenAsync(Viewer.SignedOut, "r1", seen: true);

        await store.ForgetAsync("r1");

        Assert.Equal((null, false), StateOf(store, Someone, "r1"));
        Assert.Equal((null, false), StateOf(store, Viewer.SignedOut, "r1"));
        await using RecordStoreDbContext db = _records.Contexts.CreateDbContext();
        Assert.Empty(await db.ResumePositions.ToListAsync(Ct));
        Assert.Empty(await db.SeenRecordings.ToListAsync(Ct));
    }

    [Fact]
    public async Task A_sign_in_without_a_user_id_stores_nothing()
    {
        Add(Finished("r1", durationSeconds: 600));
        using ViewingStore store = await CreateAsync();
        Viewer unknown = Viewer.Of(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ann")], "test")));

        await store.SavePositionAsync(unknown, "r1", 50);
        await store.SetSeenAsync(unknown, "r1", seen: true);

        Assert.Equal((null, false), StateOf(store, unknown, "r1"));
        Assert.Equal((null, false), StateOf(store, Viewer.SignedOut, "r1"));
        Assert.Empty(await StoredAsync());
    }

    [Fact]
    public async Task The_first_person_takes_the_old_positions_once_even_when_two_arrive_together()
    {
        Add(Finished("r1", durationSeconds: 600));
        Add(Finished("r2", durationSeconds: 600));
        await InsertUnclaimedAsync("r1", 100);
        await InsertUnclaimedAsync("r2", 200);
        Viewer other = Viewer.Person("2002");
        Viewer owner;
        using (ViewingStore store = await CreateAsync())
        {
            using var barrier = new Barrier(2);
            await Task.WhenAll(new[] { Someone, other }.Select(viewer => Task.Run(() =>
            {
                barrier.SignalAndWait();
                return store.ClaimAsync(viewer);
            })));

            owner = store.ResumePosition(Someone, "r1") is null ? other : Someone;
            AssertOwnedBy(store, owner);
        }

        using ViewingStore restarted = await CreateAsync();
        await restarted.ClaimAsync(Viewer.Person("3003"));
        AssertOwnedBy(restarted, owner);

        void AssertOwnedBy(ViewingStore store, Viewer expected)
        {
            Viewer loser = expected == Someone ? other : Someone;
            Assert.Equal((100d, 200d), (store.ResumePosition(expected, "r1"), store.ResumePosition(expected, "r2")));
            Assert.Equal((null, null), (store.ResumePosition(loser, "r1"), store.ResumePosition(loser, "r2")));
            Assert.Null(store.ResumePosition(Viewer.Person("3003"), "r1"));
        }
    }

    [Fact]
    public async Task A_signed_out_viewer_claims_nothing_and_their_later_positions_are_never_handed_over()
    {
        Add(Finished("r1", durationSeconds: 600));
        using ViewingStore store = await CreateAsync();
        await store.SavePositionAsync(Viewer.SignedOut, "r1", 100);

        await store.ClaimAsync(Viewer.SignedOut);
        await store.ClaimAsync(Someone);

        Assert.Null(store.ResumePosition(Someone, "r1"));
        Assert.Equal(100, store.ResumePosition(Viewer.SignedOut, "r1"));
    }

    [Fact]
    public async Task A_claim_that_could_not_be_stored_lands_with_the_next_write_and_keeps_newer_positions()
    {
        Add(Finished("r1", durationSeconds: 600));
        Add(Finished("r2", durationSeconds: 600));
        await InsertUnclaimedAsync("r1", 100);
        await InsertUnclaimedAsync("r2", 200);
        using (ViewingStore store = await CreateAsync())
        {
            _contexts.WritesFailing = true;
            await store.ClaimAsync(Someone);
            Assert.Equal(100, store.ResumePosition(Someone, "r1"));
            _contexts.WritesFailing = false;

            await store.SavePositionAsync(Someone, "r1", 150);
        }

        using ViewingStore restarted = await CreateAsync();
        Assert.Equal(150, restarted.ResumePosition(Someone, "r1"));
        Assert.Equal(200, restarted.ResumePosition(Someone, "r2"));
        await restarted.ClaimAsync(Viewer.Person("2002"));
        Assert.Null(restarted.ResumePosition(Viewer.Person("2002"), "r2"));
    }

    [Fact]
    public async Task Failures_never_log_who_the_viewer_is()
    {
        Viewer person = Viewer.Person("90817263");
        Add(Finished("r1", durationSeconds: 600));
        using ViewingStore store = await CreateAsync();
        _contexts.WritesFailing = true;

        await store.SavePositionAsync(person, "r1", 50);

        Assert.NotEmpty(_logs.Entries);
        Assert.DoesNotContain(_logs.Entries, entry => entry.Message.Contains(person.Key, StringComparison.Ordinal));
        Assert.DoesNotContain(person.Key, person.ToString(), StringComparison.Ordinal);
    }

    public void Dispose()
    {
        _loggers.Dispose();
        _logs.Dispose();
        _records.Dispose();
    }

    [Fact]
    public async Task A_write_that_fails_for_a_non_store_reason_faults_only_its_caller()
    {
        Add(Finished("r1", durationSeconds: 600));
        RecordStoreState state = await _records.StartAsync();
        var contexts = new BuggyContexts(_contexts);
        using var store = new ViewingStore(
            _library, contexts, state, _clock, _loggers.CreateLogger<ViewingStore>());
        await store.LoadAsync(Ct);

        contexts.Broken = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SavePositionAsync(Someone, "r1", 20));
        contexts.Broken = false;

        // The fault is logged where it happened, later writes still run, and flushing
        // (as shutdown does) does not rethrow it.
        await store.SavePositionAsync(Someone, "r1", 40);
        await store.FlushAsync(Ct);
        Assert.Equal(new Dictionary<string, double> { ["r1"] = 40 }, await StoredAsync());
        Assert.Single(_logs.Entries, entry => entry.Level == LogLevel.Error);
    }

    /// <summary>Simulates a programming error in the write path, which is not a store failure.</summary>
    private sealed class BuggyContexts(IDbContextFactory<RecordStoreDbContext> inner)
        : IDbContextFactory<RecordStoreDbContext>
    {
        public bool Broken { get; set; }

        public RecordStoreDbContext CreateDbContext() =>
            Broken ? throw new InvalidOperationException("bug (simulated)") : inner.CreateDbContext();
    }

    /// <summary>A process (re)start: the record store's startup step, then a loaded viewing store.</summary>
    private async Task<ViewingStore> CreateAsync()
    {
        RecordStoreState state = await _records.StartAsync();
        var store = new ViewingStore(
            _library, _contexts, state, _clock, _loggers.CreateLogger<ViewingStore>());
        await store.LoadAsync(Ct);
        return store;
    }

    /// <summary>Records the session, as the session store would, and adds it to the library.</summary>
    private void Add(RecordingSummary summary)
    {
        using (RecordStoreDbContext db = _records.Contexts.CreateDbContext())
        {
            db.Sessions.Add(new SessionRow
            {
                Id = summary.Id,
                Channel = summary.Channel,
                // Each seeded session is its own broadcast. Two sessions in one channel are two
                // streams, and the store's unique (channel, stream id) index refuses a second row.
                StreamId = summary.Id,
                StartedAt = summary.StartedAt,
                Status = summary.IsRecording ? SessionStatus.Recording : SessionStatus.Complete,
                EndedAt = summary.EndedAt,
                DurationSeconds = summary.IsRecording ? null : summary.DurationSeconds,
            });
            db.SessionMetadataChanges.Add(new SessionMetadataChangeRow
            {
                SessionId = summary.Id,
                At = summary.StartedAt,
                Title = summary.Title,
                Game = summary.Game,
            });
            db.SaveChanges();
        }

        _library.Upsert(summary);
    }

    private async Task InsertRowAsync(string sessionId, double position)
    {
        await using RecordStoreDbContext db = _records.Contexts.CreateDbContext();
        db.ResumePositions.Add(new ResumePositionRow
        {
            ViewerKey = Someone.Key,
            SessionId = sessionId,
            PositionSeconds = position,
            UpdatedAt = Now,
        });
        await db.SaveChangesAsync(Ct);
    }

    private static (double? Position, bool Seen) StateOf(ViewingStore store, Viewer viewer, string id) =>
        (store.ResumePosition(viewer, id), store.IsSeen(viewer, id));

    private async Task InsertUnclaimedAsync(string sessionId, double position)
    {
        await using RecordStoreDbContext db = _records.Contexts.CreateDbContext();
        db.UnclaimedResumePositions.Add(new UnclaimedResumePositionRow
        {
            SessionId = sessionId,
            PositionSeconds = position,
            UpdatedAt = Now,
        });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<Dictionary<string, double>> StoredAsync()
    {
        await using RecordStoreDbContext db = _records.Contexts.CreateDbContext();
        return await db.ResumePositions.AsNoTracking()
            .ToDictionaryAsync(row => row.SessionId, row => row.PositionSeconds, Ct);
    }

    private async Task<ResumePositionRow> SingleRowAsync()
    {
        await using RecordStoreDbContext db = _records.Contexts.CreateDbContext();
        return await db.ResumePositions.AsNoTracking().SingleAsync(Ct);
    }

    private static RecordingSummary Finished(
        string id, double? durationSeconds, bool recording = false) =>
        new(
            id,
            "ann",
            "Title",
            "Game",
            Now.AddHours(-2),
            recording ? null : Now.AddHours(-1),
            IsRecording: recording,
            durationSeconds,
            SizeBytes: 1024,
            PartCount: 1,
            SegmentCount: 10,
            HasThumbnail: false,
            Chapters: []);
}
