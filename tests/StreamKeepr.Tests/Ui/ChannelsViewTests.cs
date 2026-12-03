using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Retention;
using StreamKeepr.Infrastructure.Runtime;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Infrastructure.Twitch;
using StreamKeepr.Ui;
using StreamKeepr.Tests.Records;

namespace StreamKeepr.Tests.Ui;

public sealed class ChannelsViewTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "streamkeepr-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(Now);
    private readonly DvrStatus _status = new();
    private readonly RecordingLibrary _library = new(new FakeTimeProvider(), NullLogger<RecordingLibrary>.Instance);
    private readonly List<string> _events = [];
    private readonly FakeControl _control;
    private readonly FakeDeleter _deleter;
    private readonly FakeExports _exports;
    private readonly FakeAdmin _admin;
    private readonly FakeRetention _retention = new();
    private readonly CapturingLogger _logger = new();
    private readonly SwitchableAuth _auth = new();
    private readonly PollSchedule _schedule = new(new FakeTimeProvider(Now));
    private ChannelStore _channels = null!;

    public ChannelsViewTests()
    {
        _control = new FakeControl(_events);
        _deleter = new FakeDeleter(_events);
        _exports = new FakeExports(_events);
        _admin = new FakeAdmin(_events);
    }

    [Fact]
    public async Task Every_member_throws_without_a_signed_in_admin()
    {
        using ChannelsView view = await CreateAsync(signedIn: false);

        Assert.Throws<UnauthorizedAccessException>(() => view.All);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => view.AddAsync("ann", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => view.RemoveAsync("ann", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => view.StopAsync("ann", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => view.ResumeAsync("ann", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => view.SetKeptAsync("ann", true, default));
        Assert.Throws<UnauthorizedAccessException>(() => view.CountExpiredIfUnkept("ann"));
        Assert.Empty(_control.Calls);
        Assert.Empty(_admin.Kept);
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
    public async Task Add_remove_stop_and_resume_go_through_channel_control()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);

        await view.AddAsync("ann", default);
        await view.RemoveAsync("ann", default);
        await view.StopAsync("ann", default);
        await view.ResumeAsync("ann", default);

        Assert.Equal(["add:ann", "remove:ann", "stop:ann", "resume:ann"], _control.Calls);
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
    public async Task Removing_with_deletion_removes_the_channel_first_then_deletes_only_its_recordings()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        _library.MarkLoaded();
        _library.Upsert(Complete("a1", "ann", sizeBytes: 1, kept: true));
        _library.Upsert(Complete("a2", "ann", sizeBytes: 1));
        _library.Upsert(Complete("b1", "bob", sizeBytes: 1));
        _exports.Active["a2"] = new ExportJob("e1", "a2", ExportState.Running, 0.5, null, null);

        ChannelRemovalResult result = await view.RemoveAsync("ann", deleteRecordings: true, default);

        Assert.Equal(new ChannelRemovalResult(2, 0), result);
        Assert.Equal(["remove:ann", "delete:a1", "cancel:e1", "delete:a2"], _events);
        Assert.Contains(_logger.Messages, m => m.Contains("DeleteRecordings") && m.Contains("ann")
            && m.Contains("2 deleted") && m.Contains("0 failed"));
    }

    [Fact]
    public async Task Removing_without_deletion_leaves_every_recording()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        _library.MarkLoaded();
        _library.Upsert(Complete("a1", "ann", sizeBytes: 1));

        ChannelRemovalResult result = await view.RemoveAsync("ann", deleteRecordings: false, default);

        Assert.Equal(new ChannelRemovalResult(0, 0), result);
        Assert.Equal(["remove:ann"], _events);
    }

    [Fact]
    public async Task A_recording_that_cannot_be_deleted_is_counted_and_the_rest_still_go()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        _library.MarkLoaded();
        _library.Upsert(Complete("a1", "ann", sizeBytes: 1));
        _library.Upsert(Complete("a2", "ann", sizeBytes: 1));
        _deleter.Failures["a1"] = new IOException("locked");

        ChannelRemovalResult result = await view.RemoveAsync("ann", deleteRecordings: true, default);

        Assert.Equal(new ChannelRemovalResult(1, 1), result);
        Assert.Contains("delete:a2", _events);
    }

    [Fact]
    public async Task A_failed_removal_deletes_nothing()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        _library.MarkLoaded();
        _library.Upsert(Complete("a1", "ann", sizeBytes: 1));
        _control.RemoveFailure = new InvalidOperationException("stuck");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => view.RemoveAsync("ann", deleteRecordings: true, default));

        Assert.DoesNotContain(_events, e => e.StartsWith("delete:", StringComparison.Ordinal));
        Assert.DoesNotContain(_logger.Messages, m => m.Contains("DeleteRecordings"));
    }

    [Fact]
    public async Task A_delete_held_by_a_cancelling_export_is_retried_until_it_lands()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        _library.MarkLoaded();
        _library.Upsert(Complete("a1", "ann", sizeBytes: 1));
        _deleter.HeldAttempts["a1"] = 3;

        Task<ChannelRemovalResult> removal = view.RemoveAsync("ann", deleteRecordings: true, default);
        while (!removal.IsCompleted)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(200));
            await Task.Yield();
        }

        Assert.Equal(new ChannelRemovalResult(1, 0), await removal);
    }

    [Fact]
    public async Task A_delete_that_stays_held_is_reported_as_failed()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        _library.MarkLoaded();
        _library.Upsert(Complete("a1", "ann", sizeBytes: 1));
        _deleter.HeldAttempts["a1"] = int.MaxValue;

        Task<ChannelRemovalResult> removal = view.RemoveAsync("ann", deleteRecordings: true, default);
        while (!removal.IsCompleted)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(200));
            await Task.Yield();
        }

        Assert.Equal(new ChannelRemovalResult(0, 1), await removal);
    }

    [Fact]
    public async Task Deleting_members_throw_without_a_signed_in_admin()
    {
        using ChannelsView view = await CreateAsync(signedIn: false);

        Assert.Throws<UnauthorizedAccessException>(() => view.GetRecordingStats("ann"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => view.RemoveAsync("ann", deleteRecordings: true, default));
        Assert.Empty(_events);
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
    public async Task Removing_a_kept_channel_keeps_each_of_its_sessions_first_and_only_those()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        await _channels.AddAsync("ann", default);
        await _channels.SetKeptAsync("ann", kept: true, default);
        _library.MarkLoaded();
        _library.Upsert(Complete("a1", "ann", sizeBytes: 1));
        _library.Upsert(Complete("a2", "ann", sizeBytes: 1, kept: true));
        _library.Upsert(OpenSession("ann"));
        _library.Upsert(Complete("b1", "bob", sizeBytes: 1));

        ChannelRemovalResult result = await view.RemoveAsync("ann", deleteRecordings: false, default);

        Assert.Equal(new ChannelRemovalResult(0, 0), result);
        // Every session is kept before the channel goes; the order among sessions is not defined.
        Assert.Equal(["keep:a1", "keep:s-ann"], _events.Take(2).Order(StringComparer.Ordinal));
        Assert.Equal("remove:ann", _events[2]);
        Assert.Equal(3, _events.Count);
    }

    [Fact]
    public async Task The_plain_remove_also_keeps_the_sessions_of_a_kept_channel_first()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        await _channels.AddAsync("ann", default);
        await _channels.SetKeptAsync("ann", kept: true, default);
        _library.MarkLoaded();
        _library.Upsert(Complete("a1", "ann", sizeBytes: 1));

        await view.RemoveAsync("ann", default);

        Assert.Equal(["keep:a1", "remove:ann"], _events);
    }

    [Fact]
    public async Task Removing_an_unkept_channel_marks_nothing()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        await _channels.AddAsync("ann", default);
        _library.MarkLoaded();
        _library.Upsert(Complete("a1", "ann", sizeBytes: 1));

        await view.RemoveAsync("ann", deleteRecordings: false, default);
        await view.RemoveAsync("ann", default);

        Assert.Equal(["remove:ann", "remove:ann"], _events);
    }

    [Fact]
    public async Task Removing_a_kept_channel_with_its_recordings_deleted_marks_nothing()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        await _channels.AddAsync("ann", default);
        await _channels.SetKeptAsync("ann", kept: true, default);
        _library.MarkLoaded();
        _library.Upsert(Complete("a1", "ann", sizeBytes: 1));

        await view.RemoveAsync("ann", deleteRecordings: true, default);

        Assert.Equal(["remove:ann", "delete:a1"], _events);
    }

    [Fact]
    public async Task If_a_session_cannot_be_kept_the_kept_channel_is_not_removed()
    {
        using ChannelsView view = await CreateAsync(signedIn: true);
        await _channels.AddAsync("ann", default);
        await _channels.SetKeptAsync("ann", kept: true, default);
        _library.MarkLoaded();
        _library.Upsert(Complete("a1", "ann", sizeBytes: 1));
        _admin.KeepFailure = new IOException("locked");

        await Assert.ThrowsAsync<IOException>(
            () => view.RemoveAsync("ann", deleteRecordings: false, default));

        Assert.DoesNotContain("remove:ann", _events);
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

    private sealed class FakeAdmin(List<string> events) : IRecordingAdmin
    {
        public List<string> Kept { get; } = [];

        public Exception? KeepFailure { get; set; }

        public Task DeleteAsync(string recordingId, ClaimsPrincipal user, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task SetKeptAsync(string recordingId, bool kept, ClaimsPrincipal user, CancellationToken ct)
        {
            if (KeepFailure is not null)
                return Task.FromException(KeepFailure);
            Kept.Add(recordingId);
            events.Add($"keep:{recordingId}");
            return Task.CompletedTask;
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

        public int CountExpiredUnder(int? days) => throw new NotSupportedException();

        public int CountExpiredIfUnkept(string channel) => ExpiredIfUnkept.GetValueOrDefault(channel);

        public Task SetDaysAsync(int? days, CancellationToken ct) => throw new NotSupportedException();
    }

    private static RecordingSummary Complete(string id, string login, long? sizeBytes, bool kept = false) =>
        new(id, login, "Title", "Game", Now.AddHours(-3), Now.AddHours(-2), IsRecording: false,
            DurationSeconds: 60, SizeBytes: sizeBytes, PartCount: 1, SegmentCount: 1,
            HasThumbnail: false, Chapters: [], IsKept: kept);

    private sealed class FakeDeleter(List<string> events) : IRecordingDeleter
    {
        public Dictionary<string, Exception> Failures { get; } = [];

        public Dictionary<string, int> HeldAttempts { get; } = [];

        public Task<bool> TryDeleteAsync(
            string recordingId, CancellationToken ct, Func<RecordingSummary, bool>? stillEligible = null)
        {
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

        public event Action? Changed { add { } remove { } }

        public ExportJob Start(string recordingId, ClaimsPrincipal user, CancellationToken ct) =>
            throw new NotSupportedException();

        public ExportJob? Find(string exportId) => null;

        public ExportJob? FindByRecording(string recordingId) => Active.GetValueOrDefault(recordingId);

        public string? FilePath(string exportId) => null;

        public void Cancel(string exportId, ClaimsPrincipal user) => events.Add($"cancel:{exportId}");
    }

    private sealed class CapturingLogger : ILogger<ChannelsView>
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                    return _messages.ToArray();
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_messages)
                _messages.Add(formatter(state, exception));
        }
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
            _channels, _status, _library, _control, _schedule, _auth, _deleter, _admin, _retention, _exports,
            _clock, _logger);
    }

    private void MarkRecording(string login)
    {
        var live = new LiveStream("1", "Title", "Game", Now, ThumbnailUrl: null);
        var session = new Session($"20261111T110000Z_{login}1", login, "1", Now, _root);
        _status.Applied(
            login, null,
            new DvrState.Recording(session, new JobId(session.Id, 1), live, 0, true, 0), Now);
    }

    private static RecordingSummary OpenSession(string login) =>
        new($"s-{login}", login, "Title", "Game", Now.AddHours(-1), null, IsRecording: true,
            DurationSeconds: null, SizeBytes: null, PartCount: 1, SegmentCount: 1,
            HasThumbnail: false, Chapters: []);

    private sealed class FakeControl(List<string> events) : IChannelControl
    {
        public List<string> Calls { get; } = [];

        public Exception? RemoveFailure { get; set; }

        public Task AddChannelAsync(string login, CancellationToken ct)
        {
            Calls.Add($"add:{login}");
            return Task.CompletedTask;
        }

        public Task RemoveChannelAsync(string login, CancellationToken ct)
        {
            Calls.Add($"remove:{login}");
            events.Add($"remove:{login}");
            return RemoveFailure is null ? Task.CompletedTask : Task.FromException(RemoveFailure);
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
