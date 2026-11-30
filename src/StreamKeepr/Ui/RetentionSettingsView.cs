using Microsoft.AspNetCore.Components.Authorization;
using StreamKeepr.Infrastructure.Retention;

namespace StreamKeepr.Ui;

/// <summary>
/// The circuit's surface over the retention period (ADR-0017). Anyone can read it;
/// <see cref="SetDaysAsync"/> throws <see cref="UnauthorizedAccessException"/> without a
/// signed-in admin, so the read-only control in the UI is not the only guard.
/// </summary>
public interface IRetentionSettingsView : IDisposable
{
    /// <summary>Raised when any circuit changes the period, and when this circuit's sign-in changes.</summary>
    event Action? Changed;

    /// <summary>The period in days; null while retention is Off.</summary>
    int? Days { get; }

    /// <summary>
    /// How many complete sessions the next cleanup would delete if the period were set to
    /// <paramref name="days"/>. Zero unless the change turns retention on or shortens the period,
    /// which are the only changes that need confirming.
    /// </summary>
    int ExpiredIfSetTo(int? days);

    /// <exception cref="UnauthorizedAccessException">The circuit has no signed-in admin.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A value outside 1 to 365.</exception>
    Task SetDaysAsync(int? days, CancellationToken ct);
}

internal sealed class RetentionSettingsView : IRetentionSettingsView
{
    private readonly IRetention _retention;
    private readonly AuthenticationStateProvider _auth;

    private volatile Task<AuthenticationState> _authState;

    public RetentionSettingsView(IRetention retention, AuthenticationStateProvider auth)
    {
        _retention = retention;
        _auth = auth;
        _authState = auth.GetAuthenticationStateAsync();
        _retention.Changed += OnSourceChanged;
        _auth.AuthenticationStateChanged += OnAuthenticationStateChanged;
    }

    public event Action? Changed;

    public int? Days => _retention.Days;

    public int ExpiredIfSetTo(int? days)
    {
        bool turnsOnOrShortens = days is { } proposed && (_retention.Days is not { } current || proposed < current);
        return turnsOnOrShortens ? _retention.CountExpiredUnder(days) : 0;
    }

    public Task SetDaysAsync(int? days, CancellationToken ct)
    {
        AdminGuard.Require(_authState);
        return _retention.SetDaysAsync(days, ct);
    }

    private void OnAuthenticationStateChanged(Task<AuthenticationState> state)
    {
        _authState = state;
        Changed?.Invoke();
    }

    private void OnSourceChanged() => Changed?.Invoke();

    public void Dispose()
    {
        _retention.Changed -= OnSourceChanged;
        _auth.AuthenticationStateChanged -= OnAuthenticationStateChanged;
    }
}
