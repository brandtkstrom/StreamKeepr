using Microsoft.AspNetCore.Components.Authorization;
using StreamKeepr.Infrastructure.Emotes;

namespace StreamKeepr.Ui;

/// <summary>One third-party emote provider's app setting as Settings › Chat shows it.</summary>
public sealed record EmoteProviderToggle(string Id, string Name, bool Enabled);

/// <summary>
/// The circuit's surface over the emote providers' app settings (ADR-0011 addendum). Anyone can
/// read them; <see cref="SetEnabledAsync"/> throws <see cref="UnauthorizedAccessException"/>
/// without a signed-in admin, so the read-only control in the UI is not the only guard.
/// </summary>
public interface IEmoteSettingsView : IDisposable
{
    /// <summary>Raised when any circuit changes a provider, and when this circuit's sign-in changes.</summary>
    event Action? Changed;

    IReadOnlyList<EmoteProviderToggle> Providers { get; }

    Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct);
}

internal sealed class EmoteSettingsView : IEmoteSettingsView
{
    private readonly IEmoteProviderSettings _settings;
    private readonly AuthenticationStateProvider _auth;

    private volatile Task<AuthenticationState> _authState;

    public EmoteSettingsView(IEmoteProviderSettings settings, AuthenticationStateProvider auth)
    {
        _settings = settings;
        _auth = auth;
        _authState = auth.GetAuthenticationStateAsync();
        _settings.Changed += OnSourceChanged;
        _auth.AuthenticationStateChanged += OnAuthenticationStateChanged;
    }

    public event Action? Changed;

    public IReadOnlyList<EmoteProviderToggle> Providers =>
    [
        .. IEmoteProviderSettings.Known.Select(
            provider => new EmoteProviderToggle(provider.Id, provider.Name, _settings.IsEnabled(provider.Id))),
    ];

    public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct)
    {
        AdminGuard.Require(_authState);
        return _settings.SetEnabledAsync(providerId, enabled, ct);
    }

    private void OnAuthenticationStateChanged(Task<AuthenticationState> state)
    {
        _authState = state;
        Changed?.Invoke();
    }

    private void OnSourceChanged() => Changed?.Invoke();

    public void Dispose()
    {
        _settings.Changed -= OnSourceChanged;
        _auth.AuthenticationStateChanged -= OnAuthenticationStateChanged;
    }
}
