using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using StreamKeepr.Hosting;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Tests.Records;

namespace StreamKeepr.Tests.Storage;

public sealed class ChannelStoreTests : IDisposable
{
    private readonly TestRecordStore _records = new();

    public void Dispose() => _records.Dispose();

    [Fact]
    public async Task First_start_seeds_normalized_deduped_channels_and_a_restart_does_not_reseed()
    {
        ChannelStore store = await _records.LoadChannelStoreAsync(" Streamer ", "STREAMER", "Other");

        Assert.Equal(["streamer", "other"], store.Snapshot.Select(entry => entry.Login));

        ChannelStore restarted = await _records.LoadChannelStoreAsync("different");

        Assert.Equal(["streamer", "other"], restarted.Snapshot.Select(entry => entry.Login));
    }

    [Fact]
    public async Task Removing_every_channel_stays_empty_across_a_restart()
    {
        ChannelStore store = await _records.LoadChannelStoreAsync("streamer", "other");
        await store.RemoveAsync("streamer", CancellationToken.None);
        await store.RemoveAsync("other", CancellationToken.None);

        ChannelStore restarted = await _records.LoadChannelStoreAsync("streamer", "other");

        Assert.Empty(restarted.Snapshot);
    }

    [Fact]
    public async Task A_first_start_that_stopped_before_loading_channels_still_seeds_on_the_next_start()
    {
        // The first start migrated the record store, then a later startup step failed.
        await _records.StartAsync();

        ChannelStore restarted = await _records.LoadChannelStoreAsync("streamer");

        Assert.Equal(["streamer"], restarted.Snapshot.Select(entry => entry.Login));
    }

    [Fact]
    public async Task Loading_twice_in_one_start_does_not_reseed_an_emptied_list()
    {
        ChannelStore store = _records.CreateChannelStore(await _records.StartAsync(), "streamer");
        await store.LoadAsync(CancellationToken.None);
        await store.RemoveAsync("streamer", CancellationToken.None);

        await store.LoadAsync(CancellationToken.None);

        Assert.Empty(store.Snapshot);
    }

    [Fact]
    public async Task Invalid_seed_fails_and_stores_nothing()
    {
        ChannelStore store = _records.CreateChannelStore(await _records.StartAsync(), "BAD!");

        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(CancellationToken.None));

        ChannelStore restarted = await _records.LoadChannelStoreAsync();
        Assert.Empty(restarted.Snapshot);
    }

    [Theory]
    [InlineData("BAD!", null)]
    [InlineData("Streamer", null)]
    [InlineData("ok", "not-a-number")]
    public async Task An_invalid_stored_row_fails_load(string login, string? userId)
    {
        await _records.StartAsync();
        await using (var connection = new SqliteConnection($"Data Source={_records.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using SqliteCommand insert = connection.CreateCommand();
            insert.CommandText =
                "INSERT INTO Channels (Login, Position, Paused, UserId) VALUES ($login, 0, 0, $userId);";
            insert.Parameters.AddWithValue("$login", login);
            insert.Parameters.AddWithValue("$userId", (object?)userId ?? DBNull.Value);
            await insert.ExecuteNonQueryAsync();
        }

        ChannelStore store = _records.CreateChannelStore(await _records.StartAsync());

        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Loading_before_the_record_store_is_prepared_throws()
    {
        ChannelStore store = _records.CreateChannelStore(new RecordStoreState(), "streamer");

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Modifying_before_load_throws_and_stores_nothing()
    {
        ChannelStore store = _records.CreateChannelStore(await _records.StartAsync());

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.AddAsync("streamer", CancellationToken.None));

        ChannelStore restarted = await _records.LoadChannelStoreAsync();
        Assert.Empty(restarted.Snapshot);
    }

    [Fact]
    public async Task A_legacy_channels_file_is_neither_read_nor_written()
    {
        Directory.CreateDirectory(AppDataPaths.AppDataDirectory(_records.RecordingsRoot));
        string legacy = Path.Combine(AppDataPaths.AppDataDirectory(_records.RecordingsRoot), LegacyAppDataFiles.Channels);
        await File.WriteAllTextAsync(legacy, "[{\"login\":\"legacy\"}]");

        ChannelStore store = await _records.LoadChannelStoreAsync("seeded");
        await store.AddAsync("added", CancellationToken.None);

        Assert.Equal(["seeded", "added"], store.Snapshot.Select(entry => entry.Login));
        Assert.Equal("[{\"login\":\"legacy\"}]", await File.ReadAllTextAsync(legacy));
    }

    [Fact]
    public async Task Add_remove_pause_and_profile_raise_the_right_events()
    {
        ChannelStore store = await _records.LoadChannelStoreAsync();

        int changed = 0;
        int subscriptionsChanged = 0;
        store.Changed += () => changed++;
        store.SubscriptionsChanged += () => subscriptionsChanged++;

        ChannelEntry added = await store.AddAsync(" New_Login ", CancellationToken.None);

        Assert.Equal("new_login", added.Login);
        Assert.Equal(1, changed);
        Assert.Equal(1, subscriptionsChanged);

        await store.AddAsync("new_login", CancellationToken.None);
        Assert.Equal(1, changed);
        Assert.Equal(1, subscriptionsChanged);

        await store.SetPausedAsync("new_login", paused: true, CancellationToken.None);
        Assert.Equal(2, changed);
        Assert.Equal(1, subscriptionsChanged);

        await store.SetProfileAsync(
            "new_login", "123", "Display", avatarUrl: null, CancellationToken.None);
        Assert.Equal(3, changed);
        Assert.Equal(2, subscriptionsChanged);

        await store.SetProfileAsync(
            "new_login", "123", "Renamed", avatarUrl: "https://example/avatar.png",
            CancellationToken.None);
        Assert.Equal(4, changed);
        Assert.Equal(2, subscriptionsChanged);

        await store.SetProfileAsync(
            "new_login", "456", "Renamed", avatarUrl: null, CancellationToken.None);
        Assert.Equal(5, changed);
        Assert.Equal(3, subscriptionsChanged);

        await store.RemoveAsync("new_login", CancellationToken.None);
        Assert.Equal(6, changed);
        Assert.Equal(4, subscriptionsChanged);
        Assert.Empty(store.Snapshot);
    }

    [Fact]
    public async Task Add_remove_pause_and_profile_changes_survive_a_restart()
    {
        ChannelStore store = await _records.LoadChannelStoreAsync("seeded", "removed");
        await store.AddAsync("streamer", CancellationToken.None);
        await store.RemoveAsync("removed", CancellationToken.None);
        await store.SetPausedAsync("streamer", paused: true, CancellationToken.None);
        await store.SetProfileAsync(
            "streamer",
            "123456",
            "Streamer",
            "https://example/avatar.png",
            CancellationToken.None);

        ChannelStore restarted = await _records.LoadChannelStoreAsync("other");

        Assert.Equal(
            [
                new ChannelEntry("seeded"),
                new ChannelEntry("streamer", Paused: true, "123456", "Streamer", "https://example/avatar.png"),
            ],
            restarted.Snapshot);
    }

    [Fact]
    public async Task Concurrent_adds_are_serialized_and_all_persist()
    {
        ChannelStore store = await _records.LoadChannelStoreAsync();

        await Parallel.ForEachAsync(
            Enumerable.Range(0, 25),
            async (index, ct) => await store.AddAsync($"channel_{index}", ct));

        Assert.Equal(25, store.Snapshot.Count);
        ChannelStore restarted = await _records.LoadChannelStoreAsync();
        Assert.Equal(store.Snapshot, restarted.Snapshot);
    }

    [Fact]
    public async Task Invalid_profile_user_id_is_rejected()
    {
        ChannelStore store = await _records.LoadChannelStoreAsync();
        await store.AddAsync("streamer", CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(() => store.SetProfileAsync(
            "streamer", "not-a-number", "Streamer", null, CancellationToken.None));
    }

    [Fact]
    public async Task A_channel_starts_unkept_and_Kept_survives_a_restart()
    {
        ChannelStore store = await _records.LoadChannelStoreAsync("streamer", "other");
        Assert.False(store.IsKept("streamer"));

        await store.SetKeptAsync("streamer", kept: true, CancellationToken.None);

        Assert.True(store.IsKept("streamer"));
        Assert.False(store.IsKept("other"));
        ChannelStore restarted = await _records.LoadChannelStoreAsync();
        Assert.True(restarted.IsKept("streamer"));
        Assert.False(restarted.IsKept("other"));

        await restarted.SetKeptAsync("streamer", kept: false, CancellationToken.None);
        Assert.False(restarted.IsKept("streamer"));
    }

    [Fact]
    public async Task Keeping_is_announced_as_a_change_but_not_as_a_subscription_change()
    {
        ChannelStore store = await _records.LoadChannelStoreAsync("streamer");
        int changed = 0, subscriptions = 0;
        store.Changed += () => changed++;
        store.SubscriptionsChanged += () => subscriptions++;

        await store.SetKeptAsync("streamer", kept: true, CancellationToken.None);
        await store.SetKeptAsync("streamer", kept: true, CancellationToken.None);

        Assert.Equal(1, changed);
        Assert.Equal(0, subscriptions);
    }

    [Fact]
    public async Task A_channel_that_is_not_watched_is_never_kept_and_keeping_it_does_nothing()
    {
        ChannelStore store = await _records.LoadChannelStoreAsync("streamer");

        await store.SetKeptAsync("ghost", kept: true, CancellationToken.None);

        Assert.False(store.IsKept("ghost"));
        Assert.Equal(["streamer"], store.Snapshot.Select(entry => entry.Login));
    }

    [Fact]
    public async Task Removing_a_kept_channel_and_adding_it_again_starts_unkept()
    {
        ChannelStore store = await _records.LoadChannelStoreAsync("streamer");
        await store.SetKeptAsync("streamer", kept: true, CancellationToken.None);
        await store.RemoveAsync("streamer", CancellationToken.None);

        await store.AddAsync("streamer", CancellationToken.None);

        Assert.False(store.IsKept("streamer"));
    }

    [Fact]
    public async Task Removing_a_kept_channel_stamps_open_and_complete_sessions_and_updates_library_before_changed()
    {
        var library = new RecordingLibrary(TimeProvider.System, NullLogger<RecordingLibrary>.Instance);
        ChannelStore store = await _records.LoadChannelStoreAsync(library, "streamer", "other");
        await store.SetKeptAsync("streamer", kept: true, CancellationToken.None);

        DateTimeOffset started = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        RecordingSummary unkeptComplete = Session("20261201T120000Z_1", "streamer", started, isRecording: false, isKept: false);
        RecordingSummary keptComplete = Session("20261201T130000Z_2", "streamer", started.AddHours(1), isRecording: false, isKept: true);
        RecordingSummary unkeptOpen = Session("20261201T140000Z_3", "streamer", started.AddHours(2), isRecording: true, isKept: false);
        RecordingSummary otherUnkept = Session("20261201T150000Z_4", "other", started.AddHours(3), isRecording: false, isKept: false);
        await SeedSessionsAsync(library, unkeptComplete, keptComplete, unkeptOpen, otherUnkept);

        bool sawAllStampedDuringChanged = false;
        store.Changed += () =>
        {
            sawAllStampedDuringChanged =
                !store.IsKept("streamer") &&
                library.Find(unkeptComplete.Id)!.IsKept &&
                library.Find(keptComplete.Id)!.IsKept &&
                library.Find(unkeptOpen.Id)!.IsKept &&
                !library.Find(otherUnkept.Id)!.IsKept;
        };

        await store.RemoveAsync("STREAMER", CancellationToken.None);

        Assert.True(sawAllStampedDuringChanged);
        await using RecordStoreDbContext db = await _records.Contexts.CreateDbContextAsync();
        Dictionary<string, bool> stored = await db.Sessions.AsNoTracking()
            .ToDictionaryAsync(row => row.Id, row => row.IsKept);
        Assert.True(stored[unkeptComplete.Id]);
        Assert.True(stored[keptComplete.Id]);
        Assert.True(stored[unkeptOpen.Id]);
        Assert.False(stored[otherUnkept.Id]);
    }

    [Fact]
    public async Task Failed_kept_channel_removal_rolls_back_session_stamping_and_leaves_channel_watched()
    {
        var library = new RecordingLibrary(TimeProvider.System, NullLogger<RecordingLibrary>.Instance);
        ChannelStore store = await _records.LoadChannelStoreAsync(library, "streamer");
        await store.SetKeptAsync("streamer", kept: true, CancellationToken.None);

        DateTimeOffset started = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        RecordingSummary session = Session("20261201T120000Z_1", "streamer", started, isRecording: false, isKept: false);
        await SeedSessionsAsync(library, session);

        // Fail the Channels delete AFTER Sessions.IsKept ExecuteUpdateAsync executes in the same transaction.
        await using (var connection = new SqliteConnection($"Data Source={_records.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using SqliteCommand trigger = connection.CreateCommand();
            trigger.CommandText = """
                CREATE TRIGGER fail_channel_delete
                BEFORE DELETE ON Channels
                BEGIN
                    SELECT RAISE(ABORT, 'simulated channel delete failure');
                END;
                """;
            await trigger.ExecuteNonQueryAsync();
        }

        int changed = 0;
        store.Changed += () => changed++;

        await Assert.ThrowsAnyAsync<Exception>(() => store.RemoveAsync("streamer", CancellationToken.None));

        Assert.Equal(0, changed);
        Assert.True(store.IsKept("streamer"));
        Assert.False(library.Find(session.Id)!.IsKept);

        await using RecordStoreDbContext db = await _records.Contexts.CreateDbContextAsync();
        ChannelRow channel = await db.Channels.AsNoTracking().SingleAsync(row => row.Login == "streamer");
        Assert.True(channel.Kept);
        SessionRow storedSession = await db.Sessions.AsNoTracking().SingleAsync(row => row.Id == session.Id);
        Assert.False(storedSession.IsKept);
    }

    [Fact]
    public async Task Removing_an_unkept_channel_leaves_session_kept_flags_unchanged_and_unknown_is_noop()
    {
        var library = new RecordingLibrary(TimeProvider.System, NullLogger<RecordingLibrary>.Instance);
        ChannelStore store = await _records.LoadChannelStoreAsync(library, "streamer");
        DateTimeOffset started = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        RecordingSummary unkept = Session("20261201T120000Z_1", "streamer", started, isRecording: false, isKept: false);
        RecordingSummary kept = Session("20261201T130000Z_2", "streamer", started.AddHours(1), isRecording: false, isKept: true);
        await SeedSessionsAsync(library, unkept, kept);

        int changed = 0;
        store.Changed += () => changed++;
        await store.RemoveAsync("unknown", CancellationToken.None);
        Assert.Equal(0, changed);

        await store.RemoveAsync("streamer", CancellationToken.None);

        Assert.Equal(1, changed);
        Assert.False(library.Find(unkept.Id)!.IsKept);
        Assert.True(library.Find(kept.Id)!.IsKept);
        await using RecordStoreDbContext db = await _records.Contexts.CreateDbContextAsync();
        Assert.False((await db.Sessions.AsNoTracking().SingleAsync(row => row.Id == unkept.Id)).IsKept);
        Assert.True((await db.Sessions.AsNoTracking().SingleAsync(row => row.Id == kept.Id)).IsKept);
    }

    [Fact]
    public async Task IsKept_and_KeptState_combine_session_and_channel_flags()
    {
        ChannelStore store = await _records.LoadChannelStoreAsync("kept_chan", "plain_chan");
        await store.SetKeptAsync("kept_chan", kept: true, CancellationToken.None);
        DateTimeOffset started = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        RecordingSummary plainUnkept = Session("20261201T120000Z_1", "plain_chan", started, false, isKept: false);
        RecordingSummary plainKept = Session("20261201T120000Z_2", "plain_chan", started, false, isKept: true);
        RecordingSummary chanUnkept = Session("20261201T120000Z_3", "kept_chan", started, false, isKept: false);
        RecordingSummary chanKept = Session("20261201T120000Z_4", "kept_chan", started, false, isKept: true);
        RecordingSummary unwatched = Session("20261201T120000Z_5", "gone_chan", started, false, isKept: false);

        Assert.Equal((false, false), store.KeptState(plainUnkept));
        Assert.False(store.IsKept(plainUnkept));
        Assert.Equal((true, false), store.KeptState(plainKept));
        Assert.True(store.IsKept(plainKept));
        Assert.Equal((true, true), store.KeptState(chanUnkept));
        Assert.True(store.IsKept(chanUnkept));
        Assert.Equal((true, true), store.KeptState(chanKept));
        Assert.True(store.IsKept(chanKept));
        Assert.Equal((false, false), store.KeptState(unwatched));
        Assert.False(store.IsKept(unwatched));
    }

    private async Task SeedSessionsAsync(RecordingLibrary library, params RecordingSummary[] sessions)
    {
        await using RecordStoreDbContext db = await _records.Contexts.CreateDbContextAsync();
        foreach (RecordingSummary summary in sessions)
        {
            db.Sessions.Add(new SessionRow
            {
                Id = summary.Id,
                Channel = summary.Channel,
                StreamId = summary.Id.Split('_')[1],
                StartedAt = summary.StartedAt,
                EndedAt = summary.EndedAt,
                Status = summary.IsRecording ? SessionStatus.Recording : SessionStatus.Complete,
                IsKept = summary.IsKept,
            });
            library.Upsert(summary);
        }

        await db.SaveChangesAsync();
    }

    private static RecordingSummary Session(
        string id, string channel, DateTimeOffset startedAt, bool isRecording, bool isKept) =>
        new(
            id,
            channel,
            "Title",
            "Game",
            startedAt,
            isRecording ? null : startedAt.AddMinutes(30),
            isRecording,
            isRecording ? null : 1800,
            isRecording ? null : 1024,
            1,
            1,
            false,
            [],
            IsKept: isKept);
}
