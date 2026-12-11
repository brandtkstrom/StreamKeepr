using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Infrastructure.Retention;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Tests.Hosting;
using StreamKeepr.Tests.Records;

namespace StreamKeepr.Tests.Retention;

public sealed class ExpiredRecordingSweepTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly TestRecordStore _records = new();
    private readonly FakeTimeProvider _clock = new(Now);
    private readonly ListLoggerProvider _logs = new();
    private readonly RecordingLibrary _library;
    private readonly FakeDeleter _deleter;

    public ExpiredRecordingSweepTests()
    {
        _library = new RecordingLibrary(_clock, NullLogger<RecordingLibrary>.Instance);
        _library.MarkLoaded();
        _deleter = new FakeDeleter(_library);
    }

    public void Dispose() => _records.Dispose();

    [Fact]
    public async Task An_expired_session_is_deleted_and_unexpired_kept_and_open_ones_are_not()
    {
        ExpiredRecordingSweep sweep = await CreateAsync(retentionDays: 5);
        _library.Upsert(Complete("expired", endedDaysAgo: 6));
        _library.Upsert(Complete("fresh", endedDaysAgo: 4));
        _library.Upsert(Complete("kept", endedDaysAgo: 30) with { IsKept = true });
        _library.Upsert(Complete("open", endedDaysAgo: 30) with { IsRecording = true, EndedAt = null });

        SweepResult result = await sweep.SweepAsync(default);

        Assert.Equal(["expired"], _deleter.Deleted);
        Assert.Equal(new SweepResult(Deleted: 1, Skipped: 0, Failed: 0), result);
        Assert.Equivalent(new[] { "fresh", "kept", "open" }, _library.All.Select(s => s.Id));
    }

    [Fact]
    public async Task A_kept_channels_old_sessions_survive_and_are_swept_once_the_channel_is_un_kept()
    {
        ChannelStore channels = await _records.LoadChannelStoreAsync("alpha");
        await channels.SetKeptAsync("alpha", kept: true, default);
        ExpiredRecordingSweep sweep = await CreateAsync(retentionDays: 5, channels: channels);
        _library.Upsert(Complete("old", endedDaysAgo: 30));

        await sweep.SweepAsync(default);
        Assert.Empty(_deleter.Deleted);

        await channels.SetKeptAsync("alpha", kept: false, default);
        await sweep.SweepAsync(default);
        Assert.Equal(["old"], _deleter.Deleted);
    }

    [Fact]
    public async Task A_record_that_says_kept_survives_even_when_its_library_entry_does_not()
    {
        ExpiredRecordingSweep sweep = await CreateAsync(retentionDays: 5);
        RecordingSummary stale = Complete("kept-behind", endedDaysAgo: 30);
        _library.Upsert(stale);
        // A Keep that reached the record but not the library entry: the snapshot the sweep chose
        // from still says expired, so only the record's own answer can save the session.
        _deleter.StoredRecords["kept-behind"] = FakeDeleter.Stored(stale) with { IsKept = true };

        SweepResult result = await sweep.SweepAsync(default);

        Assert.Empty(_deleter.Deleted);
        Assert.Equal(new SweepResult(Deleted: 0, Skipped: 1, Failed: 0), result);
        Assert.NotNull(_library.Find("kept-behind"));
    }

    [Fact]
    public async Task A_session_is_deleted_at_exactly_its_expiry_and_not_a_tick_before()
    {
        ExpiredRecordingSweep sweep = await CreateAsync(retentionDays: 5);
        _library.Upsert(Complete("on-the-line", endedDaysAgo: 5));
        _library.Upsert(Summary("a-tick-early", Now.AddDays(-5).AddTicks(1)));

        await sweep.SweepAsync(default);

        Assert.Equal(["on-the-line"], _deleter.Deleted);
    }

    [Fact]
    public async Task With_retention_off_nothing_is_deleted_however_old()
    {
        ExpiredRecordingSweep sweep = await CreateAsync(retentionDays: null);
        _library.Upsert(Complete("ancient", endedDaysAgo: 3000));

        SweepResult result = await sweep.SweepAsync(default);

        Assert.Empty(_deleter.Deleted);
        Assert.Equal(new SweepResult(0, 0, 0), result);
    }

    [Fact]
    public async Task A_held_export_lease_skips_the_session_and_the_next_run_deletes_it()
    {
        ExpiredRecordingSweep sweep = await CreateAsync(retentionDays: 1);
        _library.Upsert(Complete("busy", endedDaysAgo: 2));
        _deleter.Busy.Add("busy");

        SweepResult first = await sweep.SweepAsync(default);

        Assert.Equal(new SweepResult(Deleted: 0, Skipped: 1, Failed: 0), first);
        Assert.NotNull(_library.Find("busy"));
        Assert.Contains(_logs.Entries, entry =>
            entry.Level == LogLevel.Information && entry.Message.Contains("busy", StringComparison.Ordinal)
            && entry.Message.Contains("skip", StringComparison.OrdinalIgnoreCase));

        _deleter.Busy.Clear();
        SweepResult second = await sweep.SweepAsync(default);

        Assert.Equal(new SweepResult(Deleted: 1, Skipped: 0, Failed: 0), second);
        Assert.Null(_library.Find("busy"));
    }

    [Fact]
    public async Task One_failing_delete_is_logged_leaves_the_session_listed_and_does_not_stop_the_rest()
    {
        ExpiredRecordingSweep sweep = await CreateAsync(retentionDays: 1);
        _library.Upsert(Complete("a", endedDaysAgo: 3));
        _library.Upsert(Complete("broken", endedDaysAgo: 3));
        _library.Upsert(Complete("c", endedDaysAgo: 3));
        _deleter.Fail.Add("broken");

        SweepResult result = await sweep.SweepAsync(default);

        Assert.Equal(new SweepResult(Deleted: 2, Skipped: 0, Failed: 1), result);
        Assert.NotNull(_library.Find("broken"));
        Assert.Equivalent(new[] { "a", "c" }, _deleter.Deleted);
        CapturedLogEntry warning = Assert.Single(_logs.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains("broken", warning.Message, StringComparison.Ordinal);
        Assert.IsType<IOException>(warning.Exception);
    }

    [Fact]
    public async Task A_session_kept_after_the_sweep_chose_it_is_not_deleted()
    {
        ExpiredRecordingSweep sweep = await CreateAsync(retentionDays: 1);
        _library.Upsert(Complete("late-keep", endedDaysAgo: 3));
        _deleter.BeforeDecision = id => _library.Upsert(_library.Find(id)! with { IsKept = true });

        SweepResult result = await sweep.SweepAsync(default);

        Assert.Equal(new SweepResult(Deleted: 0, Skipped: 1, Failed: 0), result);
        Assert.Empty(_deleter.Deleted);
        Assert.NotNull(_library.Find("late-keep"));
    }

    [Fact]
    public async Task A_session_that_is_already_gone_is_not_a_failure()
    {
        ExpiredRecordingSweep sweep = await CreateAsync(retentionDays: 1);
        _library.Upsert(Complete("gone", endedDaysAgo: 3));
        _deleter.Missing.Add("gone");

        SweepResult result = await sweep.SweepAsync(default);

        Assert.Equal(new SweepResult(Deleted: 0, Skipped: 1, Failed: 0), result);
        Assert.DoesNotContain(_logs.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task Each_deletion_logs_its_id_and_expiry_and_a_run_logs_one_summary()
    {
        ExpiredRecordingSweep sweep = await CreateAsync(retentionDays: 5);
        _library.Upsert(Complete("old", endedDaysAgo: 7));
        _library.Upsert(Complete("busy", endedDaysAgo: 7));
        _deleter.Busy.Add("busy");

        await sweep.SweepAsync(default);

        Assert.Contains(_logs.Entries, entry =>
            entry.Level == LogLevel.Information
            && entry.Message.Contains("old", StringComparison.Ordinal)
            && entry.Message.Contains(Now.AddDays(-2).ToString("O"), StringComparison.Ordinal));
        CapturedLogEntry summary = Assert.Single(
            _logs.Entries, entry => entry.Message.Contains("1 deleted, 1 skipped, 0 failed", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, summary.Level);
    }

    [Fact]
    public async Task The_first_run_waits_for_the_library_to_load_and_then_runs_every_hour()
    {
        var library = new RecordingLibrary(_clock, NullLogger<RecordingLibrary>.Instance);
        var deleter = new FakeDeleter(library);
        ExpiredRecordingSweep sweep = await CreateAsync(retentionDays: 1, library, deleter);
        library.Upsert(Complete("early", endedDaysAgo: 3));
        await sweep.StartAsync(default);
        try
        {
            // The service says it is waiting; until the library loads it must delete nothing.
            await _logs.WaitForAsync("waiting for the library");
            Assert.Empty(deleter.Deleted);

            library.MarkLoaded();
            await deleter.WaitForDeletesAsync(1);
            Assert.Equal(["early"], deleter.Deleted);

            library.Upsert(Complete("later", endedDaysAgo: 3));
            // Fake time moves the timer synchronously: one second short of the hour fires nothing.
            _clock.Advance(ExpiredRecordingSweep.Interval - TimeSpan.FromSeconds(1));
            Assert.Equal(["early"], deleter.Deleted);

            _clock.Advance(TimeSpan.FromSeconds(1));
            await deleter.WaitForDeletesAsync(2);
            Assert.Equal(["early", "later"], deleter.Deleted);
        }
        finally
        {
            await sweep.StopAsync(default);
        }
    }

    private async Task<ExpiredRecordingSweep> CreateAsync(
        int? retentionDays,
        RecordingLibrary? library = null,
        FakeDeleter? deleter = null,
        ChannelStore? channels = null)
    {
        library ??= _library;
        RetentionStore retention = await _records.LoadRetentionAsync(retentionDays, _clock, library, channels);
        ILogger<ExpiredRecordingSweep> logger = LoggerFactory
            .Create(builder => builder.AddProvider(_logs).SetMinimumLevel(LogLevel.Debug))
            .CreateLogger<ExpiredRecordingSweep>();
        return new ExpiredRecordingSweep(library, retention, deleter ?? _deleter, _clock, logger);
    }

    private static RecordingSummary Complete(string id, int endedDaysAgo) =>
        Summary(id, Now.AddDays(-endedDaysAgo));

    private static RecordingSummary Summary(string id, DateTimeOffset endedAt) =>
        new(
            id,
            "alpha",
            "Title",
            "Game",
            endedAt.AddHours(-2),
            endedAt,
            IsRecording: false,
            DurationSeconds: 7200,
            SizeBytes: 1,
            PartCount: 1,
            SegmentCount: 1,
            HasThumbnail: false,
            Chapters: []);

    /// <summary>Stands in for the delete core: removes the entry on success, as the real one does.</summary>
    private sealed class FakeDeleter(RecordingLibrary library) : IRecordingDeleter
    {
        private readonly List<string> _deleted = [];
        private readonly SemaphoreSlim _signal = new(0);

        public IReadOnlyList<string> Deleted
        {
            get
            {
                lock (_deleted)
                    return [.. _deleted];
            }
        }

        public HashSet<string> Busy { get; } = [];

        public HashSet<string> Fail { get; } = [];

        public HashSet<string> Missing { get; } = [];

        /// <summary>Stored records that disagree with their library entry, as a Keep that has not reached the library would.</summary>
        public Dictionary<string, SessionRecord> StoredRecords { get; } = [];

        /// <summary>Runs just before a delete is decided, as another admin action could between the snapshot and the lock.</summary>
        public Action<string>? BeforeDecision { get; set; }

        public Task<bool> TryDeleteAsync(
            string recordingId, CancellationToken ct, Func<SessionRecord, bool>? stillEligible = null)
        {
            BeforeDecision?.Invoke(recordingId);
            if (Busy.Contains(recordingId))
                return Task.FromResult(false);
            if (stillEligible is not null && library.Find(recordingId) is { } current
                && !stillEligible(StoredRecords.TryGetValue(recordingId, out SessionRecord? stored) ? stored : Stored(current)))
                return Task.FromResult(false);
            if (Missing.Contains(recordingId))
                throw new KeyNotFoundException("That recording was already deleted.");
            if (Fail.Contains(recordingId))
                throw new IOException("disk on fire");

            library.Remove(recordingId);
            lock (_deleted)
                _deleted.Add(recordingId);
            _signal.Release();
            return Task.FromResult(true);
        }

        /// <summary>The library entry as the record a real store would hand the eligibility rule.</summary>
        public static SessionRecord Stored(RecordingSummary summary) => new(
            summary.Id,
            summary.Channel,
            summary.Id,
            summary.StartedAt,
            summary.IsRecording ? SessionStatus.Recording : SessionStatus.Complete,
            [],
            summary.EndedAt,
            IsKept: summary.IsKept);

        public async Task WaitForDeletesAsync(int count)
        {
            while (Deleted.Count < count)
                await _signal.WaitAsync();
        }
    }
}
