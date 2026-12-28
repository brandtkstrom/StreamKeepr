using System.Text.Json;
using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using StreamKeepr.Components.Pages;
using StreamKeepr.Configuration;
using StreamKeepr.Components.Features.Chat;
using StreamKeepr.Infrastructure.Badges;
using StreamKeepr.Infrastructure.Emotes;
using StreamKeepr.Tests.Badges;
using StreamKeepr.Tests.Emotes;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

public sealed class ChatPaneTests
{
    private const string Chat = "chat";

    [Fact]
    public async Task Renders_a_collapsed_accessible_pane()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);

        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(parameters => parameters
            .Add(component => component.Recording, WithChat())
            .Add(component => component.Open, false));

        Assert.Equal("false", cut.Find("[data-sk-chat]").GetAttribute("data-open"));
        // The player's Chat button and C open the pane, and its Close control closes it; the pane
        // still has no toggle of its own.
        Assert.Empty(cut.FindAll("[data-sk='chat-toggle']"));
        IElement close = cut.Find("[data-sk='chat-close']");
        Assert.Equal("Close chat", close.GetAttribute("aria-label"));
        Assert.False(close.HasAttribute("aria-pressed"));
        Assert.Equal("log", cut.Find("[data-sk='chat-log']").GetAttribute("role"));
        Assert.Equal("off", cut.Find("[data-sk='chat-log']").GetAttribute("aria-live"));
        Assert.True(cut.Find("[data-sk='chat-body']").HasAttribute("inert"));
    }

    [Fact]
    public async Task Persists_the_js_invoked_open_state_through_the_scoped_preferences()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);
        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(parameters => parameters
            .Add(component => component.Recording, WithChat())
            .Add(component => component.Open, false));
        UiPreferences preferences = context.Services.GetRequiredService<UiPreferences>();

        // The module calls this for the player's Chat button, C, the Close control and Escape;
        // it must persist the opened and the closed state.
        await cut.Instance.SetChatOpen(true);
        Assert.True(preferences.ChatOpen);

        await cut.Instance.SetChatOpen(false);
        Assert.False(preferences.ChatOpen);
    }

    [Theory]
    [InlineData(true, false, false, false)] // Live, capture off: no pane (merged dark).
    [InlineData(true, true, false, true)] // Live, capture on: waiting for chat.
    [InlineData(false, false, true, true)] // Finished with captured chat: replay.
    [InlineData(false, true, false, false)] // Finished without chat: nothing to show.
    public async Task Home_shows_the_pane_for_captured_chat_or_for_live_capture_only_when_enabled(
        bool live, bool enabled, bool hasChat, bool expected)
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView view);
        context.Services.AddSingleton(Options.Create(new ChatOptions { Enabled = enabled }));
        view.FindById["r1"] = VideoPlayerTests.Recording("r1", "First") with
        {
            State = live ? RecordingState.Recording : RecordingState.Saved,
            HasChat = hasChat,
        };

        IRenderedComponent<Home> cut = context.Render<Home>(p => p.Add(c => c.RecordingId, "r1"));

        Assert.Equal(expected, cut.FindAll("[data-sk-chat]").Count == 1);
    }

    [Fact]
    public async Task A_live_library_refresh_does_not_reload_the_same_recording()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);

        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(parameters => parameters
            .Add(component => component.Recording, LiveRecording(1))
            .Add(component => component.Open, true));
        Assert.Single(context.IslandCalls(Chat), call => call.Verb == "boot");
        Assert.DoesNotContain(context.IslandCalls(Chat), call => call.Verb == "load");

        // The scoped LibraryView rebuilds a new instance every 500 ms while live because
        // DurationSec changes; the pane must not reapply the summary's stale HasChat.
        await cut.InvokeAsync(() => cut.Render(parameters => parameters
            .Add(component => component.Recording, LiveRecording(2))
            .Add(component => component.Open, true)));
        Assert.DoesNotContain(context.IslandCalls(Chat), call => call.Verb == "load");

        // A real meaningful change still reloads the module.
        await cut.InvokeAsync(() => cut.Render(parameters => parameters
            .Add(component => component.Recording, LiveRecording(3, hasChat: true))
            .Add(component => component.Open, true)));
        Assert.Single(context.IslandCalls(Chat), call => call.Verb == "load");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Initializes_the_module_with_the_any_provider_flag(bool enabled)
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);
        var provider = new StubEmoteProvider();
        context.Services.AddSingleton<IEmoteProvider>(provider);
        await context.Services.GetRequiredService<IEmoteProviderSettings>()
            .SetEnabledAsync(provider.Id, enabled, CancellationToken.None);

        context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, true));

        IslandCall init = Assert.Single(context.IslandCalls(Chat), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.Equal(enabled, payload.GetProperty("emotesEnabled").GetBoolean());
    }

    [Fact]
    public async Task Tells_the_module_the_channel_and_its_channel_colour()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);

        context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat() with { StreamerLogin = "mock_nova" })
            .Add(c => c.Open, true));

        IslandCall init = Assert.Single(context.IslandCalls(Chat), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.Equal("mock_nova", payload.GetProperty("channelLogin").GetString());
        // The drawer's colour for mock_nova (ChannelColorTests): chat and drawer agree.
        Assert.Equal(3, payload.GetProperty("channelColor").GetInt32());
    }

    [Fact]
    public async Task The_header_carries_the_title_state_and_a_close_control()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);

        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, true));

        IElement head = cut.Find("[data-sk-chat] > header");
        Assert.Equal("Chat", head.QuerySelector("svg")!.GetAttribute("data-icon"));
        Assert.Equal("true", head.QuerySelector("svg")!.GetAttribute("aria-hidden"));
        Assert.Equal("Chat replay", head.QuerySelector("[data-sk='chat-title']")!.TextContent.Trim());

        // The module swaps the glyph and label once it loads; Razor renders the loading state so
        // the header is never empty before then.
        IElement state = head.QuerySelector("[data-sk='chat-state']")!;
        Assert.Equal("loading", state.GetAttribute("data-state"));
        Assert.Equal("status", state.GetAttribute("role"));
        Assert.Equal("polite", state.GetAttribute("aria-live"));
        Assert.Equal("Loading chat…", state.GetAttribute("title"));
        Assert.Equal("Loading chat…",
            state.QuerySelector("[data-sk='chat-state-label']")!.TextContent.Trim());
        Assert.Equal("HourglassEmpty", state.QuerySelector("svg")!.GetAttribute("data-icon"));

        // A 40px Close control at the header's end, named and not a toggle.
        IElement close = head.QuerySelector("button[data-sk='chat-close']")!;
        Assert.Same(close, head.LastElementChild);
        Assert.Equal("button", close.GetAttribute("type"));
        Assert.Equal("Close chat", close.GetAttribute("aria-label"));
        Assert.Equal("Escape", close.GetAttribute("aria-keyshortcuts"));
        Assert.False(close.HasAttribute("aria-pressed"));
        Assert.Equal("Close", close.QuerySelector("svg")!.GetAttribute("data-icon"));
        Assert.Equal("true", close.QuerySelector("svg")!.GetAttribute("aria-hidden"));
    }

    [Fact]
    public async Task The_pane_has_no_sync_slider_and_sends_the_viewers_offset()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);
        context.Services.GetRequiredService<UiPreferences>().SetChatSyncOffset(2.5);

        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, true));

        Assert.Empty(cut.FindAll("[data-sk='chat-sync']"));
        // The preferences popover (#380) holds the one ChatSettings, sliders included; the pane
        // itself still has no sync control of its own.
        Assert.All(cut.FindAll("input[type='range']"), range => Assert.NotNull(range.Closest("[data-chat-prefs]")));
        IslandCall init = Assert.Single(context.IslandCalls(Chat), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.Equal(2.5, payload.GetProperty("syncOffsetSec").GetDouble());
        Assert.Equal(30, payload.GetProperty("maxSyncOffsetSec").GetDouble());
    }

    [Fact]
    public async Task A_settings_change_applies_to_the_open_pane_at_once()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);
        UiPreferences preferences = context.Services.GetRequiredService<UiPreferences>();
        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, true));

        await cut.InvokeAsync(() => preferences.SetChatSyncOffset(-3));
        // Another preference changing leaves the offset, and the pane, alone.
        await cut.InvokeAsync(() => preferences.SetTheater(true));

        IslandCall apply = Assert.Single(context.IslandCalls(Chat), call => call.Verb == "setSyncOffset");
        Assert.Equal(-3d, apply.Arguments[0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_pane_reports_the_badge_preferences(bool show)
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);
        context.Services.GetRequiredService<UiPreferences>().SetChatShowBadges(show);

        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, true));

        Assert.Equal(show ? "true" : "false",
            cut.Find("[data-sk-chat]").GetAttribute("data-badges"));
        IslandCall init = Assert.Single(context.IslandCalls(Chat), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.Equal(show, payload.GetProperty("showBadges").GetBoolean());
        Assert.False(payload.GetProperty("badgesEnabled").GetBoolean());
    }

    [Fact]
    public async Task A_registered_badge_source_enables_the_payload_flag()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);
        context.Services.AddSingleton<IBadgeSource>(new StubBadgeSource());

        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, true));

        IslandCall init = Assert.Single(context.IslandCalls(Chat), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.True(payload.GetProperty("badgesEnabled").GetBoolean());
    }

    [Fact]
    public async Task An_emote_provider_change_tells_the_open_pane_to_fetch_its_emotes_again()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);
        var provider = new StubEmoteProvider();
        context.Services.AddSingleton<IEmoteProvider>(provider);
        IEmoteProviderSettings settings = context.Services.GetRequiredService<IEmoteProviderSettings>();
        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, true));

        await cut.InvokeAsync(() => settings.SetEnabledAsync(provider.Id, true, CancellationToken.None));
        await cut.InvokeAsync(() => settings.SetEnabledAsync(provider.Id, false, CancellationToken.None));

        bool[] flags = [.. context.IslandCalls(Chat)
            .Where(call => call.Verb == "refreshEmotes")
            .Select(call => (bool)call.Arguments[0]!)];
        Assert.Equal([true, false], flags);
    }

    [Fact]
    public async Task A_badge_change_applies_without_touching_chat_sync()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);
        UiPreferences preferences = context.Services.GetRequiredService<UiPreferences>();
        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, true));

        await cut.InvokeAsync(() => preferences.SetChatShowBadges(false));

        IslandCall apply = Assert.Single(context.IslandCalls(Chat),
            call => call.Verb == "setShowBadges");
        Assert.False((bool)apply.Arguments[0]!);
        Assert.DoesNotContain(context.IslandCalls(Chat), call => call.Verb == "setSyncOffset");

        // The same value again sends nothing.
        await cut.InvokeAsync(() => preferences.SetChatShowBadges(false));
        Assert.Single(context.IslandCalls(Chat), call => call.Verb == "setShowBadges");

        // Chat sync still applies, and leaves the badges alone.
        await cut.InvokeAsync(() => preferences.SetChatSyncOffset(-3));
        Assert.Single(context.IslandCalls(Chat), call => call.Verb == "setSyncOffset");
        Assert.Single(context.IslandCalls(Chat), call => call.Verb == "setShowBadges");
    }

    [Fact]
    public async Task The_notice_sits_outside_the_footer_and_starts_hidden()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);

        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, true));

        IElement notice = cut.Find("[data-sk='chat-notice']");
        IElement footer = cut.Find("[data-sk='chat-footer']");

        // The notice is a sibling of the footer, not a child, so an error cannot keep the
        // footer (and its border and padding) alive while the viewer is at the current time.
        Assert.Equal("chat-body", notice.ParentElement!.GetAttribute("data-sk"));
        Assert.Equal("chat-body", footer.ParentElement!.GetAttribute("data-sk"));
        Assert.True(notice.HasAttribute("hidden"));
        Assert.True(footer.HasAttribute("hidden"));
        Assert.Empty(footer.QuerySelectorAll("[data-sk='chat-notice']"));
        Assert.Single(footer.QuerySelectorAll("[data-sk='chat-jump']"));
        Assert.Equal("status", notice.GetAttribute("role"));
        Assert.Equal("polite", notice.GetAttribute("aria-live"));
    }

    [Fact]
    public async Task The_phone_tab_form_has_no_header_and_starts_open()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);

        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, false)
            .Add(c => c.HideHeader, true));

        Assert.Empty(cut.FindAll("[data-sk='chat-toggle']"));
        Assert.Empty(cut.FindAll("[data-sk='chat-state']"));
        // No header means no Close control either; the tab owns its own disclosure.
        Assert.Empty(cut.FindAll("[data-sk-chat] > header"));
        Assert.Empty(cut.FindAll("[data-sk='chat-close']"));
        Assert.Equal("true", cut.Find("[data-sk-chat]").GetAttribute("data-open"));
        Assert.False(cut.Find("[data-sk='chat-body']").HasAttribute("inert"));
        // The header is omitted here, so the notice row is the only error surface; it must
        // still be part of the pane.
        Assert.Equal("chat-body",
            cut.Find("[data-sk='chat-notice']").ParentElement!.GetAttribute("data-sk"));

        IslandCall init = Assert.Single(context.IslandCalls(Chat), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.True(payload.GetProperty("open").GetBoolean());
    }

    [Fact]
    public async Task The_pane_paints_the_font_settings_for_the_first_frame_and_sends_them()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);
        UiPreferences preferences = context.Services.GetRequiredService<UiPreferences>();
        preferences.SetChatFontScale(120);
        preferences.SetChatFontWeight(700);

        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, true));

        IElement pane = cut.Find("[data-sk-chat]");
        Assert.Equal("120", pane.GetAttribute("data-font-scale"));
        Assert.Equal("700", pane.GetAttribute("data-font-weight"));

        IslandCall init = Assert.Single(context.IslandCalls(Chat), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.Equal(120, payload.GetProperty("fontScale").GetInt32());
        Assert.Equal(700, payload.GetProperty("fontWeight").GetInt32());
    }

    [Fact]
    public async Task A_font_setting_change_applies_to_the_open_pane_at_once()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);
        UiPreferences preferences = context.Services.GetRequiredService<UiPreferences>();
        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, true));

        await cut.InvokeAsync(() => preferences.SetChatFontScale(120));
        await cut.InvokeAsync(() => preferences.SetChatFontWeight(700));

        IslandCall[] applies = context.IslandCalls(Chat)
            .Where(call => call.Verb == "setTypography")
            .ToArray();
        Assert.Equal(2, applies.Length);
        Assert.Equal(120, applies[0].Arguments[0]);
        Assert.Equal(400, applies[0].Arguments[1]);
        Assert.Equal(120, applies[1].Arguments[0]);
        Assert.Equal(700, applies[1].Arguments[1]);
        Assert.DoesNotContain(context.IslandCalls(Chat), call => call.Verb == "setSyncOffset");
        Assert.DoesNotContain(context.IslandCalls(Chat), call => call.Verb == "setShowBadges");

        // The same values again send nothing.
        await cut.InvokeAsync(() => preferences.SetChatFontScale(120));
        Assert.Equal(2, context.IslandCalls(Chat).Count(call => call.Verb == "setTypography"));
    }

    // CI run 50407920328: a pane torn down while the circuit's island import was still pending
    // reached the boot with a disposed DotNetObjectReference. Serializing it threw
    // ObjectDisposedException out of OnAfterRenderAsync and the circuit died with it.
    [Fact]
    public async Task Disposing_while_the_import_is_pending_leaves_the_circuit_alive()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);
        var runtime = new PendingImportJsRuntime();
        context.Services.AddSingleton<IJSRuntime>(runtime);
        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(parameters => parameters
            .Add(component => component.Recording, WithChat())
            .Add(component => component.Open, true));

        await runtime.ImportStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cut.InvokeAsync(async () => await cut.Instance.DisposeAsync());
        await cut.InvokeAsync(() => runtime.ReleaseImport.TrySetResult(true));
        await runtime.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cut.InvokeAsync(() => { });

        // The boot still reaches the island with a live reference, then releases what it attached.
        Assert.Empty(runtime.Failures);
        Assert.Equal(1, runtime.Boots);
        Assert.Equal(1, runtime.Releases);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_pane_sends_the_smooth_scroll_preference(bool smooth)
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);
        context.Services.GetRequiredService<UiPreferences>().SetChatSmoothScroll(smooth);

        context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, true));

        IslandCall init = Assert.Single(context.IslandCalls(Chat), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.Equal(smooth, payload.GetProperty("smoothScroll").GetBoolean());
    }

    [Fact]
    public async Task A_smooth_scroll_change_applies_without_touching_other_preferences()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(
            out _, out TestLibraryView _);
        UiPreferences preferences = context.Services.GetRequiredService<UiPreferences>();
        IRenderedComponent<ChatPane> cut = context.Render<ChatPane>(p => p
            .Add(c => c.Recording, WithChat())
            .Add(c => c.Open, true));

        await cut.InvokeAsync(() => preferences.SetChatSmoothScroll(false));

        IslandCall apply = Assert.Single(context.IslandCalls(Chat),
            call => call.Verb == "setSmoothScroll");
        Assert.False((bool)apply.Arguments[0]!);
        Assert.DoesNotContain(context.IslandCalls(Chat), call => call.Verb == "setSyncOffset");
        Assert.DoesNotContain(context.IslandCalls(Chat), call => call.Verb == "setShowBadges");
        Assert.DoesNotContain(context.IslandCalls(Chat), call => call.Verb == "setTypography");

        // The same value again sends nothing.
        await cut.InvokeAsync(() => preferences.SetChatSmoothScroll(false));
        Assert.Single(context.IslandCalls(Chat), call => call.Verb == "setSmoothScroll");

        // Turning it back on sends true.
        await cut.InvokeAsync(() => preferences.SetChatSmoothScroll(true));
        bool[] values = [.. context.IslandCalls(Chat)
            .Where(call => call.Verb == "setSmoothScroll")
            .Select(call => (bool)call.Arguments[0]!)];
        Assert.Equal([false, true], values);
    }

    /// <summary>
    /// Holds the registry import until released and, like the real serializer, reads every
    /// DotNetObjectReference a call carries, so a disposed one throws where it would in a circuit.
    /// </summary>
    private sealed class PendingImportJsRuntime : IJSRuntime
    {
        public TaskCompletionSource<bool> ImportStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> ReleaseImport { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Boots { get; private set; }

        public int Releases { get; private set; }

        public TaskCompletionSource<bool> Released { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Calls the serializer refused because they carried a disposed reference.</summary>
        public List<ObjectDisposedException> Failures { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "import")
            {
                ImportStarted.TrySetResult(true);
                return new ValueTask<TValue>(ImportAsync<TValue>());
            }

            try
            {
                Serialize(args);
            }
            catch (ObjectDisposedException error)
            {
                Failures.Add(error);
                throw;
            }

            if (identifier == "boot" && args is [Chat, ..])
                Boots++;
            else if (identifier == "dispose" && args is [Chat, ..])
            {
                Releases++;
                Released.TrySetResult(true);
            }
            return ValueTask.FromResult(default(TValue)!);
        }

        private async Task<TValue> ImportAsync<TValue>()
        {
            await ReleaseImport.Task;
            return (TValue)(object)new Module(this);
        }

        private static void Serialize(object?[]? args)
        {
            foreach (object? arg in args ?? [])
            {
                if (arg is DotNetObjectReference<ChatPane> reference)
                    _ = reference.Value;
                else if (arg is object?[] nested)
                    Serialize(nested);
            }
        }

        private sealed class Module(PendingImportJsRuntime runtime) : IJSObjectReference
        {
            public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
                runtime.InvokeAsync<TValue>(identifier, args);

            public ValueTask<TValue> InvokeAsync<TValue>(
                string identifier, CancellationToken cancellationToken, object?[]? args) =>
                runtime.InvokeAsync<TValue>(identifier, cancellationToken, args);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static RecordingView WithChat() =>
        VideoPlayerTests.Recording("r1", "First") with { HasChat = true };

    private static RecordingView LiveRecording(int durationSec, bool hasChat = false) =>
        VideoPlayerTests.Recording("r1", "First") with
        {
            State = RecordingState.Recording,
            DurationSec = durationSec,
            HasChat = hasChat,
        };
}
