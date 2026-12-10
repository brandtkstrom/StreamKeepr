using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Retention;
using StreamKeepr.Infrastructure.Runtime;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Infrastructure.Twitch;
using StreamKeepr.Tests.Records;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

public sealed class ChannelsViewTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "streamkeepr-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(Now);
    private readonly DvrStatus _status = new();
    private readonly RecordingLibrary _library = new(new FakeTimeProvider(), NullLogger<RecordingLibrary>.Instance);
    private readonly FakeControl _control = new();
    private readonly FakeChannelAdmin _channelAdmin = new();
    private readonly FakeRetention _retention = new();
    private readonly SwitchableAuth _auth = new();
    private readonly PollSchedule _schedule = new(new FakeTimeProvider(Now));
    private ChannelStore _channels = null!;

    [Fact]
    public async Task Every_member_throws_without_a_signed_in_admin()
    {
        using ChannelsView view = await CreateAsync(signedIn: false);

        Assert.Throws<UnauthorizedAccessException>(() => view.All);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => view.AddAsync("ann", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => view.RemoveAsync("ann", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => view.RemoveAsync("ann", deleteRecordings: true, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => view.StopAsync("ann", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => view.ResumeAsync("ann", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => view.SetKeptAsync("ann", true, default));
        Assert.Throws<UnauthorizedAccessException>(() => view.GetRecordingStats("ann"));
        Assert.Throws<UnauthorizedAccessException>(() => view.CountExpiredIfUnkept("ann"));
        Assert.Empty(_control.Calls);
        Assert.Empty(_channelAdmin.Calls);
    }

    [Fact]
    public async Task Lists_watched_channels_by_display_name_then_login_with_their_state()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        await _channels.AddAsync(new ChannelEntry("zed", DisplayName: "Alpha"), default);
        await _channels.AddAsync(new ChannelEntry("bob", DisplayName: "beta"), default);
        await _channels.AddAsync(new ChannelEntry("amy"), default);
        await _channels.AddAsync(new ChannelEntry("cat", Paused: true, DisplayName: "Cat"), default);
        await _channels.AddAsync(new ChannelEntry("dan", DisplayName: "Dan"), default);
        await _channels.AddAsync(new ChannelEntry("eve", DisplayName: "Eve"), default);
        MarkRecording("bob");
        _status.Applied("dan", null, new DvrState.CoolingDown(Now.AddMinutes(5), null, "boom"), Now);
        _library.Upsert(OpenSession("eve"));

        IReadOnlyList<ChannelView> all = view.All;

        Assert.Equal(["zed", "amy", "bob", "cat", "dan", "eve"], all.Select(c => c.Login));
        Assert.Equal("Alpha", all[0].DisplayName);
        Assert.Equal("amy", all[1].DisplayName);
        Assert.Equal(
            [ChannelRuntimeState.Watching, ChannelRuntimeState.Watching, ChannelRuntimeState.Recording,
             ChannelRuntimeState.Paused, ChannelRuntimeState.CoolingDown, ChannelRuntimeState.Reconnecting],
            all.Select(c => c.State));
        Assert.True(all[3].IsPaused);
    }

    [Fact]
    public async Task The_pause_flag_wins_over_an_active_job()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        await _channels.AddAsync(new ChannelEntry("ann", Paused: true), default);
        MarkRecording("ann");

        ChannelView channel = Assert.Single(view.All);

        Assert.True(channel.IsPaused);
        Assert.Equal(ChannelRuntimeState.Paused, channel.State);
    }

    [Fact]
    public async Task Add_stop_and_resume_go_through_channel_control_and_remove_goes_through_channel_admin()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        _channelAdmin.NextResult = new ChannelRemovalResult(2, 1);

        await view.AddAsync("ann", default);
        await view.RemoveAsync("ann", default);
        ChannelRemovalResult deleted = await view.RemoveAsync("ann", deleteRecordings: true, default);
        await view.StopAsync("ann", default);
        await view.ResumeAsync("ann", default);

        Assert.Equal(["add:ann", "stop:ann", "resume:ann"], _control.Calls);
        Assert.Equal(new ChannelRemovalResult(2, 1), deleted);
        Assert.Equal(2, _channelAdmin.Calls.Count);
        Assert.Equal(("ann", false, "mock_admin"), _channelAdmin.Calls[0]);
        Assert.Equal(("ann", true, "mock_admin"), _channelAdmin.Calls[1]);
    }

    [Fact]
    public async Task Without_a_session_every_channel_reports_the_global_reason()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        await _channels.AddAsync(new ChannelEntry("ann", UserId: "1"), default);

        Assert.False(view.All.Single().PushConnected);
        Assert.Equal("Polling only", view.All.Single().PushReason);

        _schedule.SetPushStatus(PushStatus.NoAdminToken);
        Assert.False(view.All.Single().PushConnected);
        Assert.Equal("No admin token", view.All.Single().PushReason);

        _schedule.SetPushStatus(PushStatus.Reconnecting);
        Assert.False(view.All.Single().PushConnected);
        Assert.Equal("EventSub reconnecting", view.All.Single().PushReason);
    }

    [Fact]
    public async Task Push_is_per_channel_once_a_session_reports_coverage()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        await _channels.AddAsync(new ChannelEntry("ann", UserId: "1", DisplayName: "Ann"), default);
        await _channels.AddAsync(new ChannelEntry("bob", UserId: "2", DisplayName: "Bob"), default);
        await _channels.AddAsync(new ChannelEntry("cat", DisplayName: "Cat"), default);

        _schedule.SetPushStatus(PushStatus.FromCoverage(["ann"], watched: 3));

        ChannelView[] all = view.All.ToArray();
        Assert.Equal([true, false, false], all.Select(channel => channel.PushConnected));
        Assert.Equal(
            ["EventSub connected", "Not subscribed: refused or over capacity", "User ID not resolved yet"],
            all.Select(channel => channel.PushReason));

        // WebSocket mode waiting for a resolved channel: no socket, and the reason says why.
        _schedule.SetPushStatus(PushStatus.FromCoverage([], watched: 3, sessionOpen: false));
        Assert.Equal("User ID not resolved yet", view.All.Single(channel => channel.Login == "cat").PushReason);
    }

    [Fact]
    public async Task Source_changes_raise_one_throttled_changed_and_auth_changes_raise_at_once()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        int changed = 0;
        view.Changed += () => changed++;

        await _channels.AddAsync("ann", default);
        MarkRecording("ann");
        Assert.Equal(0, changed);
        _clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(1, changed);

        _schedule.SetPushStatus(PushStatus.NoAdminToken);
        Assert.Equal(1, changed);
        _clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(2, changed);

        _auth.Set(signedIn: false);
        Assert.Equal(3, changed);
        Assert.Throws<UnauthorizedAccessException>(() => view.All);
    }

    [Fact]
    public async Task Recording_stats_total_every_session_of_the_channel_and_flag_what_is_missing()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        _library.MarkLoaded();
        _library.Upsert(Complete("a1", "ann", sizeBytes: 100, kept: true));
        _library.Upsert(Complete("a2", "ann", sizeBytes: 50));
        _library.Upsert(Complete("b1", "bob", sizeBytes: 999));

        ChannelRecordingStats exact = view.GetRecordingStats("ann")!;
        Assert.Equal(new ChannelRecordingStats(2, 150, 1, false, false), exact);

        _library.Upsert(Complete("a3", "ann", sizeBytes: null));
        _library.Upsert(OpenSession("ann"));
        ChannelRecordingStats partial = view.GetRecordingStats("ann")!;
        Assert.Equal(new ChannelRecordingStats(4, 150, 1, true, true), partial);

        Assert.Equal(0, view.GetRecordingStats("nobody")!.Count);
    }

    [Fact]
    public async Task Recording_stats_are_unavailable_until_the_library_has_loaded()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        _library.Upsert(Complete("a1", "ann", sizeBytes: 100));

        Assert.Null(view.GetRecordingStats("ann"));
    }

    [Fact]
    public async Task Keeping_a_channel_is_stored_and_shown_on_its_view()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        await _channels.AddAsync("ann", default);
        Assert.False(view.All.Single().Kept);

        await view.SetKeptAsync("ann", kept: true, default);

        Assert.True(_channels.IsKept("ann"));
        Assert.True(view.All.Single().Kept);
        await view.SetKeptAsync("ann", kept: false, default);
        Assert.False(view.All.Single().Kept);
    }

    [Fact]
    public async Task The_un_keep_count_comes_from_retention()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        _retention.ExpiredIfUnkept["ann"] = 7;

        Assert.Equal(7, view.CountExpiredIfUnkept("ann"));
        Assert.Equal(0, view.CountExpiredIfUnkept("bob"));
    }

    [Fact]
    public async Task Recording_stats_count_every_session_of_a_kept_channel_as_kept()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        await _channels.AddAsync("ann", default);
        await _channels.SetKeptAsync("ann", kept: true, default);
        _library.MarkLoaded();
        _library.Upsert(Complete("a1", "ann", sizeBytes: 100, kept: true));
        _library.Upsert(Complete("a2", "ann", sizeBytes: 50));

        Assert.Equal(new ChannelRecordingStats(2, 150, 2, false, false), view.GetRecordingStats("ann"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private async Task<ChannelsView> CreateAsync(bool signedIn)
    {
        _channels = await TestRecordStore.LoadChannelStoreInAsync(_root);
        _auth.Set(signedIn);
        return new ChannelsView(
            _channels, _status, _library, _control, _channelAdmin, _schedule, _auth, _retention, _clock);
    }

    private void MarkRecording(string login)
    {
        var live = new LiveStream("1", "Title", "Game", Now, ThumbnailUrl: null);
        var session = new Session($"20261111T110000Z_{login}1", login, "1", Now, _root);
        _status.Applied(
            login, null,
            new DvrState.Recording(session, new JobId(session.Id, 1), live, 0, true, 0), Now);
    }

    private static RecordingSummary Complete(string id, string login, long? sizeBytes, bool kept = false) =>
        new(id, login, "Title", "Game", Now.AddHours(-3), Now.AddHours(-2), IsRecording: false,
            DurationSeconds: 60, SizeBytes: sizeBytes, PartCount: 1, SegmentCount: 1,
            HasThumbnail: false, Chapters: [], IsKept: kept);

    private static RecordingSummary OpenSession(string login) =>
        new($"s-{login}", login, "Title", "Game", Now.AddHours(-1), null, IsRecording: true,
            DurationSeconds: null, SizeBytes: null, PartCount: 1, SegmentCount: 1,
            HasThumbnail: false, Chapters: []);

    private sealed class FakeChannelAdmin : IChannelAdmin
    {
        public List<(string Login, bool DeleteRecordings, string? UserName)> Calls { get; } = [];

        public ChannelRemovalResult NextResult { get; set; } = new(0, 0);

        public Task<ChannelRemovalResult> RemoveAsync(
            string login, bool deleteRecordings, ClaimsPrincipal user, CancellationToken ct)
        {
            Calls.Add((login, deleteRecordings, user.Identity?.Name));
            return Task.FromResult(NextResult);
        }
    }

    private sealed class FakeRetention : IRetention
    {
        public Dictionary<string, int> ExpiredIfUnkept { get; } = [];

        public event Action? Changed { add { } remove { } }

        public int? Days => null;

        public TimeSpan? PeriodFor(RecordingSummary session) => throw new NotSupportedException();

        public DateTimeOffset? ExpiryOf(RecordingSummary session) => throw new NotSupportedException();

        public bool IsExpired(RecordingSummary session) => throw new NotSupportedException();

        public bool IsExpired(SessionRecord record) => throw new NotSupportedException();

        public int CountExpiredUnder(int? days) => throw new NotSupportedException();

        public int CountExpiredIfUnkept(string channel) => ExpiredIfUnkept.GetValueOrDefault(channel);

        public Task SetDaysAsync(int? days, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class FakeControl : IChannelControl
    {
        public List<string> Calls { get; } = [];

        public Task AddChannelAsync(string login, CancellationToken ct)
        {
            Calls.Add($"add:{login}");
            return Task.CompletedTask;
        }

        public Task RemoveChannelAsync(string login, CancellationToken ct)
        {
            Calls.Add($"remove:{login}");
            return Task.CompletedTask;
        }

        public Task StopRecordingAsync(string login, CancellationToken ct)
        {
            Calls.Add($"stop:{login}");
            return Task.CompletedTask;
        }

        public Task ResumeRecordingAsync(string login, CancellationToken ct)
        {
            Calls.Add($"resume:{login}");
            return Task.CompletedTask;
        }
    }

    internal sealed class SwitchableAuth : AuthenticationStateProvider
    {
        private Task<AuthenticationState> _state = Anonymous();

        public void Set(bool signedIn)
        {
            _state = signedIn
                ? Task.FromResult(new AuthenticationState(new ClaimsPrincipal(
                    new ClaimsIdentity([new Claim(ClaimTypes.Name, "mock_admin")], "test"))))
                : Anonymous();
            NotifyAuthenticationStateChanged(_state);
        }

        public override Task<AuthenticationState> GetAuthenticationStateAsync() => _state;

        private static Task<AuthenticationState> Anonymous() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }
}
