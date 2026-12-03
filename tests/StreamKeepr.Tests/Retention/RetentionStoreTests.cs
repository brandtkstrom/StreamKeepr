using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Retention;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Tests.Records;

namespace StreamKeepr.Tests.Retention;

public sealed class RetentionStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    private readonly TestRecordStore _records = new();

    public void Dispose() => _records.Dispose();

    [Fact]
    public async Task A_fresh_install_starts_off_when_no_config_is_set()
    {
        RetentionStore store = await _records.LoadRetentionAsync(seed: null);

        Assert.Null(store.Days);
    }

    [Fact]
    public async Task The_config_value_seeds_the_first_start_only()
    {
        RetentionStore first = await _records.LoadRetentionAsync(seed: 7);
        Assert.Equal(7, first.Days);

        RetentionStore restarted = await _records.LoadRetentionAsync(seed: 30);
        Assert.Equal(7, restarted.Days);

        RetentionStore configRemoved = await _records.LoadRetentionAsync(seed: null);
        Assert.Equal(7, configRemoved.Days);
    }

    [Fact]
    public async Task An_upgraded_install_with_no_config_stays_off_even_if_config_appears_later()
    {
        await _records.LoadRetentionAsync(seed: null);

        RetentionStore restarted = await _records.LoadRetentionAsync(seed: 5);

        Assert.Null(restarted.Days);
    }

    [Fact]
    public async Task A_change_is_stored_survives_a_restart_and_is_announced_once_when_it_differs()
    {
        RetentionStore store = await _records.LoadRetentionAsync(seed: null);
        int changes = 0;
        store.Changed += () => changes++;

        await store.SetDaysAsync(5, default);
        await store.SetDaysAsync(5, default);
        await store.SetDaysAsync(null, default);
        await store.SetDaysAsync(14, default);

        Assert.Equal(3, changes);
        RetentionStore restarted = await _records.LoadRetentionAsync(seed: null);
        Assert.Equal(14, restarted.Days);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(366)]
    public async Task Days_outside_one_to_365_are_rejected_and_nothing_is_stored(int days)
    {
        RetentionStore store = await _records.LoadRetentionAsync(seed: 3);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.SetDaysAsync(days, default));

        Assert.Equal(3, store.Days);
        await using RecordStoreDbContext db = await _records.Contexts.CreateDbContextAsync();
        Assert.Equal(3, (await db.RetentionSettings.SingleAsync()).Days);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(365)]
    public async Task The_boundary_values_are_accepted(int days)
    {
        RetentionStore store = await _records.LoadRetentionAsync(seed: null);

        await store.SetDaysAsync(days, default);

        Assert.Equal(days, store.Days);
    }

    [Fact]
    public async Task Expiry_is_the_end_time_plus_the_period()
    {
        RetentionStore store = await _records.LoadRetentionAsync(seed: 5);

        Assert.Equal(Now.AddHours(-1).AddDays(5), store.ExpiryOf(Complete(Now.AddHours(-1))));
    }

    [Fact]
    public async Task A_session_is_expired_at_exactly_its_expiry_instant_and_not_a_tick_before()
    {
        var clock = new FakeTimeProvider(Now);
        RetentionStore store = await _records.LoadRetentionAsync(seed: 5, clock);
        RecordingSummary session = Complete(Now.AddDays(-5));

        Assert.Equal(Now, store.ExpiryOf(session));
        Assert.True(store.IsExpired(session));

        Assert.False(store.IsExpired(Complete(Now.AddDays(-5).AddTicks(1))));
    }

    [Fact]
    public async Task Off_gives_no_period_and_no_expiry()
    {
        RetentionStore store = await _records.LoadRetentionAsync(seed: null);
        RecordingSummary session = Complete(Now.AddDays(-30));

        Assert.Null(store.PeriodFor(session));
        Assert.Null(store.ExpiryOf(session));
        Assert.False(store.IsExpired(session));
    }

    [Fact]
    public async Task An_open_session_has_no_expiry_until_it_completes_again()
    {
        RetentionStore store = await _records.LoadRetentionAsync(seed: 5);
        RecordingSummary complete = Complete(Now.AddDays(-10));
        RecordingSummary reopened = complete with { IsRecording = true, EndedAt = null };
        RecordingSummary completedAgain = complete with { EndedAt = Now.AddHours(-2) };

        Assert.Null(store.ExpiryOf(reopened));
        Assert.False(store.IsExpired(reopened));
        Assert.Equal(Now.AddHours(-2).AddDays(5), store.ExpiryOf(completedAgain));
    }

    [Fact]
    public async Task The_period_is_the_app_wide_value_for_a_session_of_a_removed_channel()
    {
        RetentionStore store = await _records.LoadRetentionAsync(seed: 9);

        Assert.Equal(TimeSpan.FromDays(9), store.PeriodFor(Complete(Now) with { Channel = "long_gone" }));
    }

    [Fact]
    public async Task Changing_the_period_moves_every_expiry_at_once()
    {
        RetentionStore store = await _records.LoadRetentionAsync(seed: 5);
        RecordingSummary session = Complete(Now);

        await store.SetDaysAsync(10, default);

        Assert.Equal(Now.AddDays(10), store.ExpiryOf(session));
    }

    [Fact]
    public async Task The_preview_counts_complete_sessions_already_expired_under_the_new_value()
    {
        var clock = new FakeTimeProvider(Now);
        var library = new RecordingLibrary(clock, NullLogger<RecordingLibrary>.Instance);
        library.Upsert(Complete(Now.AddDays(-10), id: "ten"));
        library.Upsert(Complete(Now.AddDays(-5), id: "five"));
        library.Upsert(Complete(Now.AddDays(-4), id: "four"));
        library.Upsert(Complete(Now.AddDays(-30), id: "open") with { IsRecording = true, EndedAt = null });
        RetentionStore store = await _records.LoadRetentionAsync(seed: null, clock, library);

        Assert.Equal(3, store.CountExpiredUnder(1));
        Assert.Equal(2, store.CountExpiredUnder(5));
        Assert.Equal(1, store.CountExpiredUnder(10));
        Assert.Equal(0, store.CountExpiredUnder(11));
        Assert.Equal(0, store.CountExpiredUnder(null));
    }

    [Fact]
    public async Task A_kept_session_has_no_expiry_and_giving_it_back_expires_it_at_once_when_the_time_has_passed()
    {
        var clock = new FakeTimeProvider(Now);
        RetentionStore store = await _records.LoadRetentionAsync(seed: 5, clock);
        RecordingSummary old = Complete(Now.AddDays(-30));
        RecordingSummary kept = old with { IsKept = true };

        Assert.Null(store.ExpiryOf(kept));
        Assert.False(store.IsExpired(kept));
        Assert.Equal(TimeSpan.FromDays(5), store.PeriodFor(kept));

        RecordingSummary unkept = kept with { IsKept = false };
        Assert.Equal(Now.AddDays(-25), store.ExpiryOf(unkept));
        Assert.True(store.IsExpired(unkept));
    }

    [Fact]
    public async Task The_preview_does_not_count_kept_sessions()
    {
        var clock = new FakeTimeProvider(Now);
        var library = new RecordingLibrary(clock, NullLogger<RecordingLibrary>.Instance);
        library.Upsert(Complete(Now.AddDays(-10), id: "plain"));
        library.Upsert(Complete(Now.AddDays(-10), id: "kept") with { IsKept = true });
        RetentionStore store = await _records.LoadRetentionAsync(seed: null, clock, library);

        Assert.Equal(1, store.CountExpiredUnder(5));
    }

    [Fact]
    public async Task A_session_of_a_kept_channel_has_no_expiry_and_un_keeping_the_channel_gives_it_back()
    {
        var clock = new FakeTimeProvider(Now);
        ChannelStore channels = await _records.LoadChannelStoreAsync("alpha");
        RetentionStore store = await _records.LoadRetentionAsync(seed: 5, clock, channels: channels);
        RecordingSummary old = Complete(Now.AddDays(-30));
        Assert.True(store.IsExpired(old));

        await channels.SetKeptAsync("alpha", kept: true, CancellationToken.None);

        Assert.Null(store.ExpiryOf(old));
        Assert.False(store.IsExpired(old));
        // The session's own flag was never touched, so the channel's un-keep restores it.
        await channels.SetKeptAsync("alpha", kept: false, CancellationToken.None);
        Assert.Equal(Now.AddDays(-25), store.ExpiryOf(old));
        Assert.True(store.IsExpired(old));
    }

    [Fact]
    public async Task A_kept_channel_does_not_keep_the_sessions_of_another_channel()
    {
        var clock = new FakeTimeProvider(Now);
        ChannelStore channels = await _records.LoadChannelStoreAsync("alpha", "beta");
        await channels.SetKeptAsync("beta", kept: true, CancellationToken.None);
        RetentionStore store = await _records.LoadRetentionAsync(seed: 5, clock, channels: channels);

        Assert.True(store.IsExpired(Complete(Now.AddDays(-30))));
    }

    [Fact]
    public async Task The_preview_does_not_count_the_sessions_of_a_kept_channel()
    {
        var clock = new FakeTimeProvider(Now);
        var library = new RecordingLibrary(clock, NullLogger<RecordingLibrary>.Instance);
        library.Upsert(Complete(Now.AddDays(-10), id: "a") with { Channel = "alpha" });
        library.Upsert(Complete(Now.AddDays(-10), id: "b") with { Channel = "beta" });
        ChannelStore channels = await _records.LoadChannelStoreAsync("alpha", "beta");
        await channels.SetKeptAsync("alpha", kept: true, CancellationToken.None);
        RetentionStore store = await _records.LoadRetentionAsync(seed: null, clock, library, channels);

        Assert.Equal(1, store.CountExpiredUnder(5));
    }

    [Fact]
    public async Task Un_keeping_a_channel_would_expire_only_its_old_sessions_that_are_not_individually_kept()
    {
        var clock = new FakeTimeProvider(Now);
        var library = new RecordingLibrary(clock, NullLogger<RecordingLibrary>.Instance);
        library.Upsert(Complete(Now.AddDays(-10), id: "old") with { Channel = "alpha" });
        library.Upsert(Complete(Now.AddDays(-9), id: "old2") with { Channel = "alpha" });
        library.Upsert(Complete(Now.AddDays(-10), id: "own") with { Channel = "alpha", IsKept = true });
        library.Upsert(Complete(Now.AddDays(-1), id: "fresh") with { Channel = "alpha" });
        library.Upsert(
            Complete(Now.AddDays(-10), id: "open") with { Channel = "alpha", IsRecording = true, EndedAt = null });
        library.Upsert(Complete(Now.AddDays(-10), id: "other") with { Channel = "beta" });
        ChannelStore channels = await _records.LoadChannelStoreAsync("alpha", "beta");
        await channels.SetKeptAsync("alpha", kept: true, CancellationToken.None);
        RetentionStore store = await _records.LoadRetentionAsync(seed: 5, clock, library, channels);

        Assert.Equal(2, store.CountExpiredIfUnkept("alpha"));
        Assert.Equal(1, store.CountExpiredIfUnkept("beta"));
    }

    [Fact]
    public async Task Un_keeping_a_channel_would_expire_nothing_while_retention_is_off()
    {
        var clock = new FakeTimeProvider(Now);
        var library = new RecordingLibrary(clock, NullLogger<RecordingLibrary>.Instance);
        library.Upsert(Complete(Now.AddDays(-100)));
        RetentionStore store = await _records.LoadRetentionAsync(seed: null, clock, library);

        Assert.Equal(0, store.CountExpiredIfUnkept("alpha"));
    }

    private static RecordingSummary Complete(DateTimeOffset endedAt, string id = "s1") =>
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
}
