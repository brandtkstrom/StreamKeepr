using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Infrastructure.Retention;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Tests.Records;
using StreamKeepr.Tests.Ui;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Retention;

public sealed class RetentionSettingsViewTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    private readonly TestRecordStore _records = new();
    private readonly ChannelsViewTests.SwitchableAuth _auth = new();

    public void Dispose() => _records.Dispose();

    [Fact]
    public async Task Anyone_reads_the_period_but_only_a_signed_in_admin_writes_it()
    {
        RetentionStore store = await _records.LoadRetentionAsync(seed: 5);
        _auth.Set(signedIn: false);
        using var view = new RetentionSettingsView(store, _auth);

        Assert.Equal(5, view.Days);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => view.SetDaysAsync(9, default));
        Assert.Equal(5, store.Days);

        _auth.Set(signedIn: true);
        await view.SetDaysAsync(9, default);

        Assert.Equal(9, store.Days);
        Assert.Equal(9, view.Days);
    }

    [Fact]
    public async Task Out_of_range_days_are_rejected_for_an_admin_too()
    {
        RetentionStore store = await _records.LoadRetentionAsync(seed: 5);
        _auth.Set(signedIn: true);
        using var view = new RetentionSettingsView(store, _auth);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => view.SetDaysAsync(366, default));

        Assert.Equal(5, store.Days);
    }

    [Fact]
    public async Task A_change_from_any_circuit_is_announced()
    {
        RetentionStore store = await _records.LoadRetentionAsync(seed: null);
        using var view = new RetentionSettingsView(store, _auth);
        int changed = 0;
        view.Changed += () => changed++;

        await store.SetDaysAsync(3, default);

        Assert.Equal(1, changed);
    }

    [Theory]
    [InlineData(null, 3, 2)] // turning on at 3 days: the 5- and 10-day-old sessions are expired
    [InlineData(10, 3, 2)] // shortening
    [InlineData(10, 7, 1)]
    [InlineData(3, 7, 0)] // lengthening confirms nothing
    [InlineData(3, 3, 0)] // no change
    [InlineData(3, null, 0)] // turning off
    public async Task The_confirmation_counts_complete_sessions_a_turn_on_or_shortening_would_expire(
        int? current, int? proposed, int expected)
    {
        var clock = new FakeTimeProvider(Now);
        var library = new RecordingLibrary(clock, NullLogger<RecordingLibrary>.Instance);
        library.Upsert(Complete("ten", Now.AddDays(-10)));
        library.Upsert(Complete("five", Now.AddDays(-5)));
        library.Upsert(Complete("one", Now.AddDays(-1)));
        library.Upsert(Complete("open", Now.AddDays(-30)) with { IsRecording = true, EndedAt = null });
        RetentionStore store = await _records.LoadRetentionAsync(seed: current, clock, library);
        using var view = new RetentionSettingsView(store, _auth);

        Assert.Equal(expected, view.ExpiredIfSetTo(proposed));
    }

    private static RecordingSummary Complete(string id, DateTimeOffset endedAt) =>
        new(id, "alpha", "Title", "Game", endedAt.AddHours(-1), endedAt, IsRecording: false,
            DurationSeconds: 3600, SizeBytes: 1, PartCount: 1, SegmentCount: 1, HasThumbnail: false, Chapters: []);
}
