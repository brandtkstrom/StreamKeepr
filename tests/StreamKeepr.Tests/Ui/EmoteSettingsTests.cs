using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using StreamKeepr.Components.Features.Settings;
using StreamKeepr.Infrastructure.Emotes;
using StreamKeepr.Tests.Emotes;

namespace StreamKeepr.Tests.Ui;

public sealed class EmoteSettingsTests
{
    [Fact]
    public async Task Chat_settings_ends_the_badges_row_with_an_emotes_group_of_three_providers()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out _);
        IRenderedComponent<ChatSettings> cut = context.Render<ChatSettings>();

        IElement group = cut.Find("[data-chat-settings] [data-chat-emotes]");
        Assert.Equal("Emotes", group.QuerySelector("#sk-chat-emotes-label")!.TextContent.Trim());
        Assert.Equal(
            ["BetterTTV", "7TV", "FrankerFaceZ"],
            group.QuerySelectorAll("label").Select(label => label.TextContent.Trim()));
        // The group ends the panel: after the font controls and Show badges (#379 order).
        string markup = cut.Markup;
        int badges = markup.IndexOf("data-chat-badges-help", StringComparison.Ordinal);
        int emotes = markup.IndexOf("data-chat-emotes>", StringComparison.Ordinal);
        int font = markup.IndexOf("data-chat-font-scale", StringComparison.Ordinal);
        Assert.True(font >= 0 && font < badges && badges < emotes);
    }

    [Fact]
    public async Task Signed_out_the_toggles_are_read_only_and_say_to_sign_in()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out _);
        await context.Services.GetRequiredService<IEmoteProviderSettings>()
            .SetEnabledAsync("7tv", true, default);

        IRenderedComponent<EmoteSettings> cut = context.Render<EmoteSettings>();

        Assert.All(cut.FindAll("[data-emote-provider]"), box => Assert.True(box.HasAttribute("disabled")));
        Assert.True(cut.Find("[data-emote-provider='7tv']").HasAttribute("checked"));
        Assert.False(cut.Find("[data-emote-provider='bttv']").HasAttribute("checked"));
        Assert.Contains("Sign in to change", cut.Find("[data-chat-emotes-help]").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_admin_toggles_a_provider_and_it_saves_at_once()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out _);
        context.AddAuthorization().SetAuthorized("mock_admin");
        IEmoteProviderSettings settings = context.Services.GetRequiredService<IEmoteProviderSettings>();

        IRenderedComponent<EmoteSettings> cut = context.Render<EmoteSettings>();

        Assert.All(cut.FindAll("[data-emote-provider]"), box => Assert.False(box.HasAttribute("disabled")));
        Assert.DoesNotContain("Sign in to change", cut.Find("[data-chat-emotes-help]").TextContent, StringComparison.Ordinal);

        cut.Find("[data-emote-provider='7tv']").Change(true);

        Assert.True(settings.IsEnabled("7tv"));
        Assert.True(cut.Find("[data-emote-provider='7tv']").HasAttribute("checked"));
        Assert.Empty(cut.FindAll("[data-chat-emotes-error]"));
    }

    [Fact]
    public async Task A_change_from_elsewhere_updates_an_open_group()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out _);
        IRenderedComponent<EmoteSettings> cut = context.Render<EmoteSettings>();

        await cut.InvokeAsync(() => context.Services.GetRequiredService<IEmoteProviderSettings>()
            .SetEnabledAsync("ffz", true, default));

        Assert.True(cut.Find("[data-emote-provider='ffz']").HasAttribute("checked"));
    }
}
