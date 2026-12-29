using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using StreamKeepr.Configuration;
using StreamKeepr.Components.Layout;
using StreamKeepr.Infrastructure.Storage;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Components.Features.Details;
using StreamKeepr.Components.Features.Player;
using StreamKeepr.Components.Pages;
using StreamKeepr.Infrastructure.Emotes;
using StreamKeepr.Tests.Emotes;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

public sealed class HomePlayerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
    private const string Player = "player";

    [Fact]
    public async Task A_known_recording_renders_the_player_in_the_player_slot()
    {
        await using BunitContext context = CreateContext(out _);

        IRenderedComponent<Home> cut = context.Render<Home>(p => p.Add(c => c.RecordingId, "r1"));

        Assert.NotNull(cut.Find("[data-slot='player'] [data-sk-player]"));
        Assert.NotNull(cut.Find("[data-slot='details'] [data-recording-details]"));
        Assert.Equal(["player", "details"], cut.FindAll("[data-slot]").Select(s => s.GetAttribute("data-slot")));
    }

    [Fact]
    public async Task The_player_names_the_channel_by_its_display_name_for_the_lock_screen()
    {
        await using BunitContext context = CreateContext(out _, out TestLibraryView view);
        view.StreamerItems = [new StreamerView("ann", "Chef Ann", null, false, false, true, 2, Now)];

        context.Render<Home>(p => p.Add(c => c.RecordingId, "r1"));

        IslandCall init = Assert.Single(context.IslandCalls(Player), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.Equal("Chef Ann", payload.GetProperty("streamerName").GetString());
    }

    [Fact]
    public async Task The_player_is_told_what_is_up_next_and_again_only_when_that_changes()
    {
        await using BunitContext context = CreateContext(out _, out TestLibraryView view);
        RecordingView open = view.FindById["r1"];
        RecordingView next = open with { Id = "r9", Title = "Ninth", StreamId = "999" };
        view.UpNextById["r1"] = new UpNextView(next, []);

        IRenderedComponent<Home> cut = context.Render<Home>(p => p.Add(c => c.RecordingId, "r1"));

        IslandCall init = Assert.Single(context.IslandCalls(Player), call => call.Verb == "boot");
        JsonElement offered = init.Json(1).GetProperty("upNext").GetProperty("next");
        Assert.Equal("Ninth", offered.GetProperty("title").GetString());
        // The next recording's own watch URL, carrying the one-shot play intent.
        string href = offered.GetProperty("href").GetString()!;
        Assert.StartsWith(next.AddressPath, href, StringComparison.Ordinal);
        Assert.Contains("autoplay", href, StringComparison.Ordinal);
        Assert.Equal("signed-out", init.Json(1).GetProperty("viewer").GetString());

        await cut.InvokeAsync(view.RaiseChanged);
        Assert.DoesNotContain(context.IslandCalls(Player), call => call.Verb == "setUpNext");

        view.UpNextById["r1"] = new UpNextView(null, [next]);
        await cut.InvokeAsync(view.RaiseChanged);
        cut.WaitForAssertion(() =>
        {
            IslandCall update = Assert.Single(context.IslandCalls(Player), call => call.Verb == "setUpNext");
            Assert.Equal("r1", update.Arguments[0]);
            Assert.Equal("r9", Assert.Single(((EndCardView)update.Arguments[1]!).Suggestions).Id);
        });
    }

    [Fact]
    public async Task The_canonical_route_picks_the_recording_by_stream_id_and_ignores_the_channel()
    {
        await using BunitContext context = CreateContext(out _);

        // The channel segment is a claim about the recording, not what selects it. A stale or
        // hand-edited channel still lands on the recording the stream id names.
        IRenderedComponent<Home> cut = context.Render<Home>(p => p
            .Add(c => c.Channel, "someone-else")
            .Add(c => c.StreamId, "431290119"));

        Assert.NotNull(cut.Find("[data-slot='player'] [data-sk-player]"));
        Assert.Contains("Second", cut.Find("[data-slot='details']").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stream_id_that_names_nothing_renders_no_player()
    {
        await using BunitContext context = CreateContext(out _);

        IRenderedComponent<Home> cut = context.Render<Home>(p => p
            .Add(c => c.Channel, "ann")
            .Add(c => c.StreamId, "999999999"));

        Assert.Empty(cut.FindAll("[data-sk-player]"));
    }

    [Fact]
    public async Task The_library_page_has_no_player()
    {
        await using BunitContext context = CreateContext(out _);

        IRenderedComponent<Home> cut = context.Render<Home>();

        Assert.Empty(cut.FindAll("[data-sk-player]"));
        Assert.Empty(cut.FindAll("[data-sk-stats]"));
    }

    [Fact]
    public async Task The_library_page_clears_theater_when_no_recording_is_selected()
    {
        const string theaterCookie =
            """{"v":1,"drawer":"expanded","theater":true,"stats":false,"details":true,"collapsed":[]}""";
        await using BunitContext context = CreateContext(out _, theaterCookie);
        UiPreferences preferences = context.Services.GetRequiredService<UiPreferences>();

        IRenderedComponent<Home> cut = context.Render<Home>(p => p.Add(c => c.RecordingId, "r1"));
        Assert.True(preferences.Theater);

        cut.Render(p => p.Add(c => c.RecordingId, (string?)null));

        Assert.False(preferences.Theater);
    }

    [Fact]
    public async Task The_statistics_overlay_renders_once_inside_the_player_and_shares_its_open_state()
    {
        const string openCookie =
            """{"v":1,"drawer":"expanded","theater":false,"stats":true,"details":true,"collapsed":[]}""";
        await using BunitContext context = CreateContext(out _, openCookie);

        IRenderedComponent<Home> cut = context.Render<Home>(p => p.Add(c => c.RecordingId, "r1"));

        Assert.Single(cut.FindAll("[data-sk-stats]"));
        Assert.Single(cut.FindAll("[data-slot='player'] [data-sk-player] [data-sk-stats]"));
        Assert.Equal("true", cut.Find("[data-sk-stats]").GetAttribute("data-open"));
        Assert.False(cut.Find("[data-sk-stats]").HasAttribute("hidden"));
        Assert.Equal("true", cut.Find("[data-sk='stats']").GetAttribute("aria-pressed"));
        // The viewer chart left the stats: it is the viewer chip's drawer inside the title block.
        Assert.Single(cut.FindAll("[data-slot='details'] [data-details-summary] [data-viewers-panel] [data-sk='viewer-chart']"));
        Assert.Empty(cut.FindAll("[data-slot='viewers']"));
    }

    [Fact]
    public async Task A_selection_intent_reaches_the_player_once_and_is_stripped_from_the_url()
    {
        await using BunitContext context = CreateContext(out _);
        NavigationManager navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/r/r1?q=chef&autoplay=1");

        IRenderedComponent<Home> cut = context.Render<Home>(p => p
            .Add(c => c.RecordingId, "r1"));

        IslandCall init = Assert.Single(context.IslandCalls(Player), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.True(payload.GetProperty("autoplay").GetBoolean());
        cut.WaitForAssertion(() => Assert.Equal("/r/r1?q=chef", new Uri(navigation.Uri).PathAndQuery));
    }

    [Fact]
    public async Task A_reload_opens_paused_at_the_saved_position()
    {
        // The circuit-expiry fallback (#441): reconnect.js reloads the current URL, which no longer
        // carries ?autoplay=1 (A_selection_intent_reaches_the_player_once_and_is_stripped_from_the_url).
        await using BunitContext context = CreateContext(out _, out TestLibraryView view);
        view.FindById["r1"] = view.FindById["r1"] with { ResumeSec = 754.5 };
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/r/r1");

        context.Render<Home>(p => p.Add(c => c.RecordingId, "r1"));

        IslandCall init = Assert.Single(context.IslandCalls(Player), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.False(payload.GetProperty("autoplay").GetBoolean());
        Assert.Equal(754.5, payload.GetProperty("resumeSec").GetDouble());
    }

    [Fact]
    public async Task A_later_recording_does_not_inherit_the_selection_intent()
    {
        await using BunitContext context = CreateContext(out _);
        NavigationManager navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/r/r1?autoplay=1");

        IRenderedComponent<Home> cut = context.Render<Home>(p => p.Add(c => c.RecordingId, "r1"));
        cut.WaitForAssertion(() => Assert.Equal("/r/r1", new Uri(navigation.Uri).PathAndQuery));

        cut.Render(p => p.Add(c => c.RecordingId, "r2"));

        IslandCall load = Assert.Single(context.IslandCalls(Player), call => call.Verb == "load");
        JsonElement payload = load.Json(0);
        Assert.False(payload.GetProperty("autoplay").GetBoolean());
    }

    [Fact]
    public async Task Re_selecting_the_open_recording_plays_without_reloading()
    {
        await using BunitContext context = CreateContext(out _);
        NavigationManager navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/r/r1");

        IRenderedComponent<Home> cut = context.Render<Home>(p => p.Add(c => c.RecordingId, "r1"));
        Assert.Single(context.IslandCalls(Player), call => call.Verb == "boot");
        Assert.DoesNotContain(context.IslandCalls(Player), call => call.Verb == "load");

        navigation.NavigateTo("/r/r1?autoplay=1");
        cut.Render(p => p.Add(c => c.RecordingId, "r1"));

        cut.WaitForAssertion(() =>
            Assert.Contains(context.IslandCalls(Player), call => call.Verb == "play"));
        Assert.DoesNotContain(context.IslandCalls(Player), call => call.Verb == "load");
        Assert.Equal("/r/r1", new Uri(navigation.Uri).PathAndQuery);
    }

    [Fact]
    public async Task Changing_recording_keeps_the_same_player_instance()
    {
        await using BunitContext context = CreateContext(out _);
        IRenderedComponent<Home> cut = context.Render<Home>(p => p.Add(c => c.RecordingId, "r1"));
        VideoPlayer before = cut.FindComponent<VideoPlayer>().Instance;

        cut.Render(p => p.Add(c => c.RecordingId, "r2"));

        Assert.Same(before, cut.FindComponent<VideoPlayer>().Instance);
        Assert.Single(context.IslandCalls(Player), call => call.Verb == "boot");
        Assert.Single(context.IslandCalls(Player), call => call.Verb == "load");
    }

    [Fact]
    public async Task The_details_card_renders_once_and_survives_a_recording_change()
    {
        await using BunitContext context = CreateContext(out _);
        IRenderedComponent<Home> cut = context.Render<Home>(p => p.Add(c => c.RecordingId, "r1"));
        RecordingDetails before = cut.FindComponents<RecordingDetails>().Single().Instance;

        Assert.Equal("First", cut.Find("[data-details-title]").TextContent);

        cut.Render(p => p.Add(c => c.RecordingId, "r2"));

        Assert.Same(before, cut.FindComponents<RecordingDetails>().Single().Instance);
        Assert.Single(cut.FindAll("[data-recording-details]"));
        Assert.Equal("Second", cut.Find("[data-details-title]").TextContent);
    }

    [Fact]
    public async Task Below_md_the_player_sits_above_the_chat_info_and_stats_tabs()
    {
        await using BunitContext context = CreateContext(out _, out TestLibraryView view);
        view.FindById["r1"] = VideoPlayerTests.Recording("r1", "First") with { HasChat = true };

        IRenderedComponent<Home> home = RenderShell(context, compact: true);

        Assert.NotNull(home.Find("[data-watch-top] [data-slot='player'] [data-sk-player]"));
        // The title block lives in the Info tab, so nothing sits between the player and the tabs.
        Assert.NotNull(home.Find("[role='tabpanel'] [data-watch-summary] [data-details-summary]"));
        Assert.NotNull(home.Find("[data-watch-top] + [data-watch-tabs]"));
        Assert.Equal(
            "true",
            home.Find("[data-watch-summary] [data-details-summary]").GetAttribute("data-compact"));
        Assert.NotNull(home.Find("[data-watch-summary] [data-details-category]"));
        Assert.NotNull(home.Find("[data-watch-summary] [data-details-chapters]"));
        Assert.Empty(home.FindAll("[data-watch-summary] [data-details-size]"));
        Assert.NotNull(home.Find("[data-watch-summary] [data-details-streamer]"));
        Assert.NotNull(home.Find("[data-watch-summary] [data-details-start]"));
        Assert.NotNull(home.Find("[data-watch-summary] [data-details-duration]"));
        Assert.Equal(
            ["Chat", "Info", "Stats"],
            home.FindAll("[role='tab']").Select(tab => tab.TextContent.Trim()));
        Assert.Equal("true", home.Find("[role='tab']").GetAttribute("aria-selected"));
        Assert.Empty(home.FindAll("[data-slot='details']"));
        Assert.Empty(home.FindAll("[data-slot='viewers']"));
        Assert.NotNull(home.Find("[role='tabpanel'] [data-chat-tab] [data-sk-chat]"));
        // The chat preferences control sits in the tab bar, not above the pane.
        Assert.NotNull(home.Find("[data-watch-tabs] [data-chat-prefs][data-placement='tab']"));
        Assert.Empty(home.FindAll("[role='tabpanel'] [data-chat-prefs]"));
        // Info: the title block, then the export row, then the chapters.
        Assert.NotNull(home.Find("[data-info-tab] [data-details-summary] ~ [data-details-extra]"));
        Assert.NotNull(home.Find("[data-info-tab] [data-details-extra] ~ [data-chapters-tab] [data-chapter-list]"));
        Assert.Equal(
            "tab",
            home.Find("[role='tabpanel'] [data-sk-stats]").GetAttribute("data-chrome"));
        // The Stats tab leads with the viewer chart, with no Viewers panel header.
        Assert.NotNull(home.Find("[role='tabpanel'] [data-viewers-panel] ~ [data-sk-stats]"));
        Assert.NotNull(home.Find("[role='tabpanel'] [data-viewers-panel] [data-sk='viewer-chart']"));
        Assert.Empty(home.FindAll("[role='tabpanel'] [data-viewers-panel] [data-collapsible-toggle]"));
        // The Chat tab owns its disclosure: the pane has no header toggle of its own.
        Assert.Empty(home.FindAll("[data-sk='chat-toggle']"));
    }

    [Fact]
    public async Task Below_md_a_recording_without_chapters_has_no_chapters_section_in_info()
    {
        await using BunitContext context = CreateContext(out _, out TestLibraryView view);
        view.FindById["r1"] = VideoPlayerTests.Recording("r1", "First") with { HasChat = true, Chapters = [] };

        IRenderedComponent<Home> home = RenderShell(context, compact: true);

        Assert.Equal(["Chat", "Info", "Stats"], home.FindAll("[role='tab']").Select(tab => tab.TextContent.Trim()));
        Assert.NotNull(home.Find("[data-info-tab] [data-details-summary]"));
        Assert.Empty(home.FindAll("[data-chapters-tab]"));
    }

    [Fact]
    public async Task Below_md_the_chapters_section_follows_custom_chapters_between_zero_and_one()
    {
        await using BunitContext context = CreateContext(out _, out TestLibraryView view);
        RecordingView recording = VideoPlayerTests.Recording("r1", "First") with { HasChat = true, Chapters = [] };
        view.FindById["r1"] = recording;
        IRenderedComponent<Home> home = RenderShell(context, compact: true);
        Assert.Empty(home.FindAll("[data-chapters-tab]"));

        // Adding the first custom chapter reveals the section; deleting it hides it again.
        view.FindById["r1"] = recording with { Chapters = [new Chapter(0, "Start", "") { CustomId = 1 }] };
        view.RaiseChanged();
        home.WaitForAssertion(() =>
            Assert.Contains("Start", home.Find("[data-chapters-tab] [data-chapter]").TextContent));

        view.FindById["r1"] = recording;
        view.RaiseChanged();
        home.WaitForAssertion(() => Assert.Empty(home.FindAll("[data-chapters-tab]")));
    }

    [Fact]
    public async Task Below_md_a_recording_without_chat_opens_on_info_with_no_chat_tab_or_control()
    {
        await using BunitContext context = CreateContext(out _, out TestLibraryView view);
        view.FindById["r1"] = VideoPlayerTests.Recording("r1", "First") with { HasChat = false };

        IRenderedComponent<Home> home = RenderShell(context, compact: true);

        Assert.Equal(["Info", "Stats"], home.FindAll("[role='tab']").Select(tab => tab.TextContent.Trim()));
        Assert.Equal("true", home.Find("[role='tab']").GetAttribute("aria-selected"));
        Assert.Empty(home.FindAll("[data-chat-prefs]"));
        Assert.Empty(home.FindAll("[data-sk-chat]"));
    }

    [Fact]
    public async Task Md_and_up_the_title_block_is_followed_by_the_chapters_panel()
    {
        await using BunitContext context = CreateContext(out _, out TestLibraryView view);
        view.FindById["r1"] = VideoPlayerTests.Recording("r1", "First");

        IRenderedComponent<Home> home = RenderShell(context, compact: false);

        Assert.NotNull(home.Find("[data-slot='details'] [data-recording-details] [data-details-title]"));
        Assert.NotNull(home.Find("[data-slot='details'] [data-chapters-panel] [data-chapter]"));
        Assert.Empty(home.FindAll("[role='tab']"));
    }

    [Fact]
    public async Task Crossing_the_breakpoint_keeps_the_player_instance_and_swaps_the_tabs()
    {
        await using BunitContext context = CreateContext(out _, out TestLibraryView view);
        view.FindById["r1"] = VideoPlayerTests.Recording("r1", "First") with { HasChat = true };

        IRenderedComponent<CompactHost> host = context.Render<CompactHost>(parameters => parameters
            .Add(component => component.Compact, false));
        VideoPlayer before = host.FindComponent<VideoPlayer>().Instance;
        Assert.NotNull(host.Find("[data-slot='details'] [data-recording-details]"));

        host.Render(parameters => parameters.Add(component => component.Compact, true));

        Assert.Same(before, host.FindComponent<VideoPlayer>().Instance);
        Assert.NotNull(host.Find("[role='tab']"));
        Assert.Empty(host.FindAll("[data-slot='details']"));
    }

    [Fact]
    public async Task Watch_top_marks_chat_availability_even_below_md_and_omits_it_without_chat()
    {
        await using BunitContext context = CreateContext(out _, out TestLibraryView view);
        view.FindById["r1"] = VideoPlayerTests.Recording("r1", "First") with { HasChat = true };

        IRenderedComponent<Home> withChat = RenderShell(context, compact: true);
        Assert.True(withChat.Find("[data-watch-top]").HasAttribute("data-watch-has-chat"));

        view.FindById["r1"] = VideoPlayerTests.Recording("r1", "First") with { HasChat = false };
        IRenderedComponent<Home> withoutChat = RenderShell(context, compact: true);
        Assert.False(withoutChat.Find("[data-watch-top]").HasAttribute("data-watch-has-chat"));
    }

    private static IRenderedComponent<Home> RenderShell(BunitContext context, bool compact) =>
        context.Render<Home>(parameters => parameters
            .Add(component => component.RecordingId, "r1")
            .AddCascadingValue(AppShell.CompactCascade, compact));

    private static BunitContext CreateContext(out BunitJSModuleInterop module, string? statsCookie = null) =>
        CreateContext(out module, out _, statsCookie);

    internal static BunitContext CreateContext(
        out BunitJSModuleInterop module,
        out TestLibraryView view,
        string? statsCookie = null,
        bool signedIn = false)
    {
        view = new TestLibraryView();
        view.FindById["r1"] = VideoPlayerTests.Recording("r1", "First", streamId: "431290118");
        view.FindById["r2"] = VideoPlayerTests.Recording("r2", "Second", streamId: "431290119");

        var context = new BunitContext();

        context.Services.AddStreamKeeprMudServices();
        module = context.Setup();
        context.Services.AddLogging();

        var store = new TestClientStateStore();
        if (statsCookie is not null)
            store.Cookies[UiPreferences.CookieName] = statsCookie;
        context.Services.AddSingleton<IClientStateStore>(store);
        context.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        context.Services.AddScoped<ViewerClock>();
        context.Services.AddScoped<UiPreferences>();
        context.Services.AddScoped<ViewerPanelState>();
        context.Services.AddScoped<PlayerBridge>();
        context.Services.AddSingleton<IExportService>(new TestExportService());
        context.Services.AddSingleton<IChannelsView>(new TestChannelsView());
        // Emote providers are an app setting (all off, like a fresh database without config).
        context.Services.AddSingleton<IEmoteProviderSettings>(new FakeEmoteProviderSettings());
        context.Services.AddScoped<IEmoteSettingsView, EmoteSettingsView>();
        context.Services.AddSingleton<IRecordingAdmin>(new TestRecordingAdmin());
        context.Services.AddSingleton<StreamKeepr.Infrastructure.Storage.IAudioOnlyAvailability>(new TestAudioOnlyAvailability());
        if (signedIn)
            context.AddAuthorization().SetAuthorized("mock_admin");
        else
            context.AddAuthorization().SetNotAuthorized();
        context.Services.AddSingleton<IViewingStore>(new TestViewingStore());
        context.Services.AddScoped<CurrentViewer>();
        context.Services.AddSingleton<ILibraryView>(view);

        // Production defaults: chat capture and third-party emotes are off.
        context.Services.AddSingleton(Options.Create(new ChatOptions()));
        return context;
    }

    // Renders Home under a cascading compact flag so the test can cross Breakpoint.Md.
    private sealed class CompactHost : ComponentBase
    {
        [Parameter] public bool Compact { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<CascadingValue<bool>>(0);
            builder.AddAttribute(1, nameof(CascadingValue<bool>.Name), AppShell.CompactCascade);
            builder.AddAttribute(2, nameof(CascadingValue<bool>.Value), Compact);
            builder.AddAttribute(3, nameof(CascadingValue<bool>.ChildContent), (RenderFragment)(content =>
            {
                content.OpenComponent<Home>(0);
                content.AddAttribute(1, nameof(Home.RecordingId), "r1");
                content.CloseComponent();
            }));
            builder.CloseComponent();
        }
    }
}
