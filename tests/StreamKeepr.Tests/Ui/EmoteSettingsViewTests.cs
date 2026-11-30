using StreamKeepr.Infrastructure.Emotes;
using StreamKeepr.Tests.Emotes;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

public sealed class EmoteSettingsViewTests
{
    [Fact]
    public async Task Anyone_reads_the_three_providers_but_only_a_signed_in_admin_writes()
    {
        var settings = new FakeEmoteProviderSettings();
        var auth = new ChannelsViewTests.SwitchableAuth();
        auth.Set(signedIn: false);
        using var view = new EmoteSettingsView(settings, auth);

        Assert.Equal(
            ["BetterTTV", "7TV", "FrankerFaceZ"],
            view.Providers.Select(provider => provider.Name));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => view.SetEnabledAsync("bttv", true, default));
        Assert.False(settings.IsEnabled("bttv"));

        auth.Set(signedIn: true);
        await view.SetEnabledAsync("bttv", true, default);

        Assert.True(settings.IsEnabled("bttv"));
        Assert.True(view.Providers.Single(provider => provider.Id == "bttv").Enabled);

        auth.Set(signedIn: false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => view.SetEnabledAsync("bttv", false, default));
        Assert.True(settings.IsEnabled("bttv"));
    }

    [Fact]
    public async Task A_change_from_any_circuit_is_announced()
    {
        var settings = new FakeEmoteProviderSettings();
        var auth = new ChannelsViewTests.SwitchableAuth();
        auth.Set(signedIn: true);
        using var view = new EmoteSettingsView(settings, auth);
        int changed = 0;
        view.Changed += () => changed++;

        await settings.SetEnabledAsync("7tv", true, default);

        Assert.Equal(1, changed);
    }
}
