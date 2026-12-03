using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Retention;
using StreamKeepr.Infrastructure.Runtime;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Infrastructure.Twitch;

namespace StreamKeepr.Ui;

/// <summary>
/// What removing a channel could also delete. <see cref="KnownBytes"/> sums only the sessions
/// whose size is known, so it is a lower bound while <see cref="HasOpenCapture"/> or
/// <see cref="HasUnknownSize"/> is true.
/// </summary>
public sealed record ChannelRecordingStats(
    int Count, long KnownBytes, int KeptCount, bool HasOpenCapture, bool HasUnknownSize);

/// <summary>How many of a removed channel's recordings were deleted, and how many could not be.</summary>
public sealed record ChannelRemovalResult(int Deleted, int Failed);

public enum ChannelRuntimeState { Recording, Reconnecting, Watching, Paused, CoolingDown }

/// <summary>One watched channel as the Settings page shows it.</summary>
public sealed record ChannelView(
    string Login,
    string DisplayName,
    string? AvatarUrl,
    bool IsWatched,
    bool IsPaused,
    ChannelRuntimeState State,
    bool PushConnected,
    string PushReason,
    bool Kept = false);

/// <summary>
/// The circuit's channel-management surface (backend-for-UI contract §3). Every member throws
/// <see cref="UnauthorizedAccessException"/> without a signed-in admin; the UI hides the page,
/// but this is the guard.
/// </summary>
public interface IChannelsView : IDisposable
{
    event Action? Changed;

    IReadOnlyList<ChannelView> All { get; }

    /// <summary>Validates the login through Helix and starts watching it.</summary>
    Task AddAsync(string login, CancellationToken ct);

    /// <summary>
    /// Finalizes any open session and stops watching; recordings are kept. A Kept channel's
    /// sessions are first marked individually Kept, so removing the channel never leaves them
    /// subject to retention (ADR-0018); if that fails the channel is not removed.
    /// </summary>
    Task RemoveAsync(string login, CancellationToken ct);

    /// <summary>
    /// Marks the channel Kept (every session of it is kept, present and future) or gives each
    /// session its own kept state back. Callers confirm an un-keep with
    /// <see cref="CountExpiredIfUnkept"/> first.
    /// </summary>
    Task SetKeptAsync(string login, bool kept, CancellationToken ct);

    /// <summary>
    /// How many of the channel's complete sessions retention would delete at once if the channel
    /// stopped being Kept: the ones not individually kept and already past the period.
    /// </summary>
    int CountExpiredIfUnkept(string login);

    /// <summary>
    /// What <see cref="RemoveAsync(string, bool, CancellationToken)"/> would delete for the channel,
    /// or null while the library has not finished loading (a count then would be wrong, not zero).
    /// </summary>
    ChannelRecordingStats? GetRecordingStats(string login);

    /// <summary>
    /// Removes the channel, then (when <paramref name="deleteRecordings"/>) permanently deletes every
    /// recording the channel owns at that moment, kept ones included, cancelling any export first.
    /// Deleting is best effort per recording; the removal itself already succeeded, so a failure
    /// is counted in the result, never thrown. If the removal fails nothing is deleted.
    /// </summary>
    Task<ChannelRemovalResult> RemoveAsync(string login, bool deleteRecordings, CancellationToken ct);

    /// <summary>Finalizes any open capture and parks the channel in Paused.</summary>
    Task StopAsync(string login, CancellationToken ct);

    /// <summary>Clears Paused and nudges the poller.</summary>
    Task ResumeAsync(string login, CancellationToken ct);
}

public sealed class ChannelsView : IChannelsView
{
    private readonly ChannelStore _channels;
    private readonly DvrStatus _status;
    private readonly RecordingLibrary _library;
    private readonly IChannelControl _control;
    private readonly PollSchedule _schedule;
    private readonly AuthenticationStateProvider _auth;
    private readonly IRecordingDeleter _deleter;
    private readonly IRecordingAdmin _admin;
    private readonly IRetention _retention;
    private readonly IExportService _exports;
    private readonly TimeProvider _clock;
    private readonly ILogger<ChannelsView> _logger;
    private readonly ThrottledSignal _throttle;

    private volatile Task<AuthenticationState> _authState;
    private int _disposed;

    public ChannelsView(
        ChannelStore channels,
        DvrStatus status,
        RecordingLibrary library,
        IChannelControl control,
        PollSchedule schedule,
        AuthenticationStateProvider auth,
        IRecordingDeleter deleter,
        IRecordingAdmin admin,
        IRetention retention,
        IExportService exports,
        TimeProvider clock,
        ILogger<ChannelsView> logger)
    {
        _deleter = deleter;
        _admin = admin;
        _retention = retention;
        _exports = exports;
        _clock = clock;
        _logger = logger;
        _channels = channels;
        _status = status;
        _library = library;
        _control = control;
        _schedule = schedule;
        _auth = auth;
        _throttle = new ThrottledSignal(clock);
        _throttle.Fired += OnThrottleFired;

        _authState = auth.GetAuthenticationStateAsync();
        _auth.AuthenticationStateChanged += OnAuthenticationStateChanged;
        _channels.Changed += OnSourceChanged;
        _status.Changed += OnSourceChanged;
        _library.Changed += OnSourceChanged;
        _schedule.Changed += OnSourceChanged;
    }

    public event Action? Changed;

    public IReadOnlyList<ChannelView> All
    {
        get
        {
            RequireAdmin();
            IReadOnlyDictionary<string, DvrSnapshot> status = _status.Current;
            PushStatus push = _schedule.Push;
            var openSessions = _library.All
                .Where(recording => recording.IsRecording)
                .Select(recording => recording.Channel)
                .ToHashSet(StringComparer.Ordinal);

            return _channels.Snapshot
                .Select(entry => Build(
                    entry, status.GetValueOrDefault(entry.Login), openSessions, push))
                .OrderBy(view => view.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(view => view.Login, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public Task AddAsync(string login, CancellationToken ct)
    {
        RequireAdmin();
        return _control.AddChannelAsync(login, ct);
    }

    public async Task RemoveAsync(string login, CancellationToken ct)
    {
        RequireAdmin();
        await KeepSessionsOfKeptChannelAsync(login, ct).ConfigureAwait(false);
        await _control.RemoveChannelAsync(login, ct).ConfigureAwait(false);
    }

    public Task SetKeptAsync(string login, bool kept, CancellationToken ct)
    {
        RequireAdmin();
        return _channels.SetKeptAsync(login, kept, ct);
    }

    public int CountExpiredIfUnkept(string login)
    {
        RequireAdmin();
        return _retention.CountExpiredIfUnkept(login);
    }

    /// <summary>
    /// Removing a Kept channel drops the flag that was keeping its sessions, so each session
    /// takes it over first (ADR-0018). A failure propagates before the channel is touched.
    /// </summary>
    private async Task KeepSessionsOfKeptChannelAsync(string login, CancellationToken ct)
    {
        if (!_channels.IsKept(login))
            return;

        ClaimsPrincipal user = _authState.IsCompletedSuccessfully
            ? _authState.Result.User
            : new ClaimsPrincipal();
        foreach (RecordingSummary recording in OwnedBy(login).Where(recording => !recording.IsKept))
            await _admin.SetKeptAsync(recording.Id, kept: true, user, ct).ConfigureAwait(false);
    }

    public ChannelRecordingStats? GetRecordingStats(string login)
    {
        RequireAdmin();
        if (!_library.IsLoaded)
            return null;

        int count = 0, kept = 0;
        bool channelKept = _channels.IsKept(login);
        long bytes = 0;
        bool open = false, unknown = false;
        foreach (RecordingSummary recording in OwnedBy(login))
        {
            count++;
            if (recording.IsKept || channelKept)
                kept++;
            if (recording.IsRecording)
                open = true;
            else if (recording.SizeBytes is long size)
                bytes += size;
            else
                unknown = true;
        }

        return new ChannelRecordingStats(count, bytes, kept, open, unknown);
    }

    public async Task<ChannelRemovalResult> RemoveAsync(
        string login, bool deleteRecordings, CancellationToken ct)
    {
        RequireAdmin();
        if (!deleteRecordings)
        {
            await RemoveAsync(login, ct).ConfigureAwait(false);
            return new ChannelRemovalResult(0, 0);
        }

        await _control.RemoveChannelAsync(login, ct).ConfigureAwait(false);

        // Read after the removal: the capture it finalized is a complete recording by now, and
        // the channel can no longer start another.
        ClaimsPrincipal user = _authState.IsCompletedSuccessfully
            ? _authState.Result.User
            : new ClaimsPrincipal();
        int deleted = 0, failed = 0;
        foreach (RecordingSummary recording in OwnedBy(login))
        {
            if (await TryDeleteAsync(recording.Id, user, ct).ConfigureAwait(false))
                deleted++;
            else
                failed++;
        }

        _logger.LogInformation(
            "Channel control {Action} applied to {Channel}: {Deleted} deleted, {Failed} failed.",
            "DeleteRecordings", login, deleted, failed);
        return new ChannelRemovalResult(deleted, failed);
    }

    private RecordingSummary[] OwnedBy(string login) => _library.All
        .Where(recording => string.Equals(recording.Channel, login, StringComparison.OrdinalIgnoreCase))
        .ToArray();

    private const int DeleteAttempts = 10;
    private static readonly TimeSpan DeleteRetryDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Cancels the recording's export, then deletes it. A cancelled running export releases its
    /// lease asynchronously, so a delete that reports "held" is retried briefly.
    /// </summary>
    private async Task<bool> TryDeleteAsync(string recordingId, ClaimsPrincipal user, CancellationToken ct)
    {
        try
        {
            if (_exports.FindByRecording(recordingId) is { IsActive: true } export)
                _exports.Cancel(export.Id, user);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            // The export finished or vanished on its own: nothing left to cancel.
        }

        for (int attempt = 1; attempt <= DeleteAttempts; attempt++)
        {
            try
            {
                if (await _deleter.TryDeleteAsync(recordingId, ct).ConfigureAwait(false))
                    return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not delete recording {RecordingId}.", recordingId);
                return false;
            }

            if (attempt < DeleteAttempts)
                await Task.Delay(DeleteRetryDelay, _clock, ct).ConfigureAwait(false);
        }

        _logger.LogWarning("Recording {RecordingId} stayed held by an export or delete.", recordingId);
        return false;
    }

    public Task StopAsync(string login, CancellationToken ct)
    {
        RequireAdmin();
        return _control.StopRecordingAsync(login, ct);
    }

    public Task ResumeAsync(string login, CancellationToken ct)
    {
        RequireAdmin();
        return _control.ResumeRecordingAsync(login, ct);
    }

    internal static ChannelRuntimeState StateOf(
        ChannelEntry entry, DvrSnapshot? snapshot, bool hasOpenSession) =>
        entry.Paused || snapshot?.State is DvrState.Paused
            ? ChannelRuntimeState.Paused
            : snapshot?.ActiveJob is not null && snapshot.State is DvrState.Recording
                ? ChannelRuntimeState.Recording
                : snapshot?.State is DvrState.CoolingDown
                    ? ChannelRuntimeState.CoolingDown
                    : hasOpenSession
                        ? ChannelRuntimeState.Reconnecting
                        : ChannelRuntimeState.Watching;

    private static ChannelView Build(
        ChannelEntry entry,
        DvrSnapshot? snapshot,
        HashSet<string> openSessions,
        PushStatus push) =>
        new(
            entry.Login,
            string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.Login : entry.DisplayName,
            entry.AvatarUrl,
            IsWatched: true,
            entry.Paused,
            StateOf(entry, snapshot, openSessions.Contains(entry.Login)),
            push.Covers(entry.Login),
            PushReason(entry, push),
            entry.Kept);

    /// <summary>
    /// Why this channel does or does not have push. With a live session the answer is per
    /// channel; otherwise every channel shares the session's reason.
    /// </summary>
    internal static string PushReason(ChannelEntry entry, PushStatus push) =>
        push.Covers(entry.Login) ? PushStatus.ConnectedReason
        : entry.UserId is null && push.State == PushState.PartialCoverage ? "User ID not resolved yet"
        : !push.HasSession ? push.Reason
        : "Not subscribed: refused or over capacity";

    private void RequireAdmin()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        AdminGuard.Require(_authState);
    }

    private void OnAuthenticationStateChanged(Task<AuthenticationState> state)
    {
        _authState = state;
        Changed?.Invoke();
    }

    private void OnSourceChanged() => _throttle.Signal();

    private void OnThrottleFired() => Changed?.Invoke();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _throttle.Fired -= OnThrottleFired;
        _throttle.Dispose();

        _auth.AuthenticationStateChanged -= OnAuthenticationStateChanged;
        _channels.Changed -= OnSourceChanged;
        _status.Changed -= OnSourceChanged;
        _library.Changed -= OnSourceChanged;
        _schedule.Changed -= OnSourceChanged;
    }
}
