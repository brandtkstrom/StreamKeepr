using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using StreamKeepr.Components.Features.Chat;
using StreamKeepr.Components.Features.Settings;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

public sealed class ChatPreferencesPopoverTests
{
    private static BunitContext CreateContext() =>
        HomePlayerTests.CreateContext(out _, out TestLibraryView _);

    [Fact]
    public async Task Renders_a_closed_named_trigger_that_controls_the_panel()
    {
        await using BunitContext context = CreateContext();

        IRenderedComponent<ChatPreferencesPopover> cut = context.Render<ChatPreferencesPopover>();

        IElement trigger = cut.Find("[data-chat-prefs-trigger]");
        IElement panel = cut.Find("[data-chat-prefs-panel]");
        Assert.Equal("Chat preferences", trigger.GetAttribute("aria-label"));
        Assert.Equal("false", trigger.GetAttribute("aria-expanded"));
        Assert.False(string.IsNullOrEmpty(panel.Id));
        Assert.Equal(panel.Id, trigger.GetAttribute("aria-controls"));
        Assert.True(panel.HasAttribute("hidden"));
        // A hidden role="dialog" would still own Escape and the player's keys document-wide.
        Assert.NotEqual("dialog", panel.GetAttribute("role"));
        Assert.Equal("Chat preferences", panel.GetAttribute("aria-label"));
    }

    [Fact]
    public async Task The_panel_is_the_compact_chat_settings_with_the_scope_note_and_settings_link()
    {
        await using BunitContext context = CreateContext();

        IRenderedComponent<ChatPreferencesPopover> cut = context.Render<ChatPreferencesPopover>();

        IElement panel = cut.Find("[data-chat-prefs-panel]");
        // The one ChatSettings component, not a copy: every chat preference control is there,
        // without the Settings page's section card or heading.
        IElement settings = panel.QuerySelector("[data-chat-settings]")!;
        Assert.NotNull(settings.QuerySelector("[data-chat-sync-range]"));
        Assert.NotNull(settings.QuerySelector("[data-chat-badges]"));
        Assert.NotNull(settings.QuerySelector("[data-chat-smooth-scroll]"));
        Assert.NotNull(settings.QuerySelector("[data-chat-font-scale]"));
        Assert.NotNull(settings.QuerySelector("[data-chat-font-weight]"));
        Assert.Empty(panel.QuerySelectorAll("section"));
        Assert.Empty(settings.QuerySelectorAll("h2, h3"));
        // Its ids differ from the Settings page's, which can share a page with the popover.
        Assert.NotEqual("sk-chat-sync-range", settings.QuerySelector("[data-chat-sync-range]")!.Id);
        Assert.NotEqual("sk-chat-smooth-scroll-help",
            settings.QuerySelector("[data-chat-smooth-scroll]")!.GetAttribute("aria-describedby"));
        Assert.Contains("Applies to every recording", panel.TextContent, StringComparison.Ordinal);
        Assert.Equal("/settings#chat", panel.QuerySelector("a[data-chat-prefs-settings-link]")!.GetAttribute("href"));
        Assert.Equal("Close chat preferences",
            panel.QuerySelector("[data-chat-prefs-close]")!.GetAttribute("aria-label"));
    }

    [Fact]
    public async Task Changing_a_preference_in_the_panel_saves_it_for_the_settings_page()
    {
        await using BunitContext context = CreateContext();
        UiPreferences preferences = context.Services.GetRequiredService<UiPreferences>();
        IRenderedComponent<ChatPreferencesPopover> cut = context.Render<ChatPreferencesPopover>();

        await cut.Find("[data-chat-badges]").ChangeAsync(new() { Value = false });
        await cut.Find("[data-chat-smooth-scroll]").ChangeAsync(new() { Value = false });

        Assert.False(preferences.ChatShowBadges);
        Assert.False(preferences.ChatSmoothScroll);
        IRenderedComponent<ChatSettings> page = context.Render<ChatSettings>();
        Assert.False(page.Find("[data-chat-badges]").HasAttribute("checked"));
        Assert.False(page.Find("[data-chat-smooth-scroll]").HasAttribute("checked"));
    }

    [Fact]
    public async Task The_desktop_pane_header_carries_the_trigger_and_the_phone_tab_form_does_not()
    {
        await using BunitContext context = CreateContext();

        IRenderedComponent<ChatPane> desktop = context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, true));
        IRenderedComponent<ChatPane> phone = context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, true)
            .Add(c => c.HideHeader, true));

        Assert.Single(desktop.FindAll("[data-sk-chat] > header [data-chat-prefs-trigger]"));
        // The phone Chat tab has no header; Home renders the control in the tab bar instead.
        Assert.Empty(phone.FindAll("[data-chat-prefs-trigger]"));
    }

    private static RecordingView WithChat() =>
        VideoPlayerTests.Recording("r1", "First") with { HasChat = true };
}
