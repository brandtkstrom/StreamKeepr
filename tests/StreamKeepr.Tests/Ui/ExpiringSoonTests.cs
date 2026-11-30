using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

public sealed class ExpiringSoonTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_window_is_twenty_four_hours()
    {
        Assert.Equal(TimeSpan.FromHours(24), ExpiringSoon.Window);
    }

    [Fact]
    public void A_session_expiring_in_23_hours_is_listed_and_one_in_25_is_not()
    {
        RecordingView[] selected = [.. ExpiringSoon.Within(
            [With("in-23h", Now.AddHours(23)), With("in-25h", Now.AddHours(25))], Now)];

        Assert.Equal(["in-23h"], selected.Select(r => r.Id));
    }

    [Fact]
    public void The_window_includes_exactly_24_hours_and_excludes_a_tick_beyond_it()
    {
        RecordingView[] selected = [.. ExpiringSoon.Within(
            [With("edge", Now.AddHours(24)), With("past-edge", Now.AddHours(24).AddTicks(1))], Now)];

        Assert.Equal(["edge"], selected.Select(r => r.Id));
    }

    [Fact]
    public void Sessions_already_expired_are_listed_first_and_the_order_is_soonest_first_then_by_id()
    {
        RecordingView[] selected = [.. ExpiringSoon.Within(
        [
            With("c", Now.AddHours(5)),
            With("b", Now.AddHours(1)),
            With("expired", Now.AddDays(-3)),
            With("a", Now.AddHours(1)),
        ], Now)];

        Assert.Equal(["expired", "a", "b", "c"], selected.Select(r => r.Id));
    }

    [Fact]
    public void Kept_open_and_retention_off_sessions_have_no_expiry_so_none_is_listed()
    {
        RecordingView[] selected = [.. ExpiringSoon.Within(
        [
            With("kept", expiresAt: null) with { IsKept = true },
            With("open", expiresAt: null) with { State = RecordingState.Recording },
            With("off", expiresAt: null),
        ], Now)];

        Assert.Empty(selected);
    }

    [Fact]
    public void Every_qualifying_session_is_listed_with_no_cap()
    {
        RecordingView[] many = [.. Enumerable.Range(0, 60).Select(i => With($"s{i:00}", Now.AddMinutes(i)))];

        Assert.Equal(60, ExpiringSoon.Within(many, Now).Count());
    }

    [Theory]
    [InlineData(-3, "Deleting soon")]
    [InlineData(0, "Deleting soon")]
    [InlineData(30, "Expires in 1m")]
    [InlineData(59 * 60, "Expires in 59m")]
    [InlineData(3600, "Expires in 1h")]
    [InlineData(4 * 3600 + 1800, "Expires in 4h 30m")]
    [InlineData(2 * 3600 + 14 * 60 + 59, "Expires in 2h 14m")]
    [InlineData(5 * 3600, "Expires in 5h")]
    [InlineData(23 * 3600 + 3599, "Expires in 23h 59m")]
    public void The_countdown_reads_in_the_duration_format_and_says_deleting_soon_once_expired(
        int secondsUntil, string expected)
    {
        Assert.Equal(expected, ExpiringSoon.Countdown(Now.AddSeconds(secondsUntil), Now));
    }

    private static RecordingView With(string id, DateTimeOffset? expiresAt) =>
        new(
            id, "ann", "Title", "Game", Now.AddDays(-9), Now.AddDays(-9).AddHours(2), 7200,
            RecordingState.Saved, 1, 1, 1, null, $"/media/ann/{id}/index.m3u8", null, [],
            ExpiresAt: expiresAt);
}
