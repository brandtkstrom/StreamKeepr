using System.Text.Json;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using StreamKeepr.Components.Features.Player;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

public sealed class VideoPlayerTests
{
    private const string Player = "player";
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);

    // Keep in step with HOOKS in VideoPlayer.razor.js; the Vitest fixture mirrors these.
    private static readonly string[] Hooks =
    [
        "video", "title", "streamer", "chapter", "chapter-title", "chip", "center", "spinner", "overlay", "overlay-message",
        "retry", "seek", "buffered", "played", "ticks", "knob", "hover-time", "play", "back",
        "forward", "mute", "volume", "volume-level", "current", "duration", "speed", "speed-menu",
        "stats", "chat", "edge", "live", "waiting", "pip", "theater", "fullscreen",
        "add-chapter", "chapter-popover", "chapter-popover-time", "chapter-popover-input",
        "chapter-popover-error", "chapter-popover-cancel", "chapter-popover-save",
    ];

    [Fact]
    public void Renders_the_skeleton_the_module_expects_with_a_bare_video()
    {
        using BunitContext context = CreateContext(out _);

        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p =>
            p.Add(c => c.Recording, Recording("r1", "First")));

        foreach (string hook in Hooks)
            Assert.Single(cut.FindAll($"[data-sk='{hook}']"));

        var video = cut.Find("video");
        Assert.False(video.HasAttribute("controls"));
        Assert.False(video.HasAttribute("autoplay"));
        Assert.True(video.HasAttribute("playsinline"));
        Assert.Equal("metadata", video.GetAttribute("preload"));
        Assert.Equal("/thumbs/r1.jpg", video.GetAttribute("poster"));

        var seek = cut.Find("[data-sk='seek']");
        Assert.Equal("slider", seek.GetAttribute("role"));
        Assert.Equal("0", seek.GetAttribute("tabindex"));
        Assert.Equal("true", seek.GetAttribute("aria-disabled"));
        Assert.Equal("0:00 of 1:00:00", seek.GetAttribute("aria-valuetext"));

        // The title strip's chapter line starts hidden; the module names the chapter it finds.
        var chapter = cut.Find("[data-sk='chapter']");
        Assert.True(chapter.HasAttribute("hidden"));
        Assert.Equal("streamer", chapter.PreviousElementSibling?.GetAttribute("data-sk"));

        // The live control is the way back from a review position. It starts hidden, names the
        // action, and carries the short phone label as well as the full one.
        var live = cut.Find("[data-sk='live']");
        Assert.True(live.HasAttribute("hidden"));
        Assert.Equal("Jump to live edge", live.GetAttribute("aria-label"));
        Assert.Contains("Jump to live", live.TextContent);
        Assert.Contains("Live", live.TextContent);

        Assert.Equal(
            ["0.5", "1", "1.5", "2"],
            cut.FindAll("[data-sk='speed-menu'] [role='menuitemradio']").Select(i => i.GetAttribute("data-rate")));
    }

    [Theory]
    [InlineData("center", "PlayArrow")]
    [InlineData("play", "PlayArrow")]
    [InlineData("back", "Replay10")]
    [InlineData("forward", "Forward10")]
    [InlineData("mute", "VolumeUp")]
    [InlineData("stats", "QueryStats")]
    [InlineData("add-chapter", "BookmarkAdd")]
    [InlineData("chat", "Chat")]
    [InlineData("pip", "PictureInPictureAlt")]
    [InlineData("theater", "WidthWide")]
    [InlineData("fullscreen", "Fullscreen")]
    public void Controls_draw_the_Material_Rounded_glyph_as_inline_svg(string control, string glyph)
    {
        using BunitContext context = CreateContext(out _);

        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p =>
            p.Add(c => c.Recording, Recording("r1", "First")));

        var svg = cut.Find($"[data-sk='{control}'] > svg");
        Assert.Equal(glyph, svg.GetAttribute("data-icon"));
        Assert.Equal("true", svg.GetAttribute("aria-hidden"));
        Assert.Equal("", cut.Find($"[data-sk='{control}']").TextContent.Trim());
    }

    [Fact]
    public void The_chat_toggle_waits_for_a_chat_pane_and_names_the_C_shortcut()
    {
        using BunitContext context = CreateContext(out _);

        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p =>
            p.Add(c => c.Recording, Recording("r1", "First")));

        var chat = cut.Find("[data-sk='chat']");
        Assert.Equal("Chat", chat.GetAttribute("aria-label"));
        Assert.Equal("C", chat.GetAttribute("aria-keyshortcuts"));
        Assert.Equal("false", chat.GetAttribute("aria-pressed"));
        Assert.True(chat.HasAttribute("hidden"));
        // It sits beside the stats toggle.
        Assert.Equal("stats", chat.PreviousElementSibling?.GetAttribute("data-sk"));
    }

    [Fact]
    public void Every_speed_item_carries_the_check_glyph_and_the_error_overlay_its_icon()
    {
        using BunitContext context = CreateContext(out _);

        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p =>
            p.Add(c => c.Recording, Recording("r1", "First")));

        Assert.All(
            cut.FindAll("[data-sk='speed-menu'] [role='menuitemradio']"),
            item => Assert.Equal("Check", item.QuerySelector("svg")?.GetAttribute("data-icon")));
        Assert.Equal("Error", cut.Find("[data-sk='overlay'] > svg").GetAttribute("data-icon"));
    }

    [Fact]
    public void The_payload_carries_the_audio_only_url_only_when_the_recording_offers_it()
    {
        using BunitContext context = CreateContext(out _);
        var availability = (TestAudioOnlyAvailability)context.Services
            .GetRequiredService<IAudioOnlyAvailability>();
        availability.Offered.Add("r2");

        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(
            p => p.Add(c => c.Recording, Recording("r1", "First")));
        JsonElement boot = Assert.Single(context.IslandCalls(Player), call => call.Verb == "boot").Json(1);
        Assert.Equal(JsonValueKind.Null, boot.GetProperty("audioOnlyUrl").ValueKind);

        cut.Render(p => p.Add(c => c.Recording, Recording("r2", "Second")));
        JsonElement load = context.IslandCalls(Player).Last(call => call.Verb == "load").Json(0);
        Assert.Equal("/media/ann/r2/audio/index.m3u8", load.GetProperty("audioOnlyUrl").GetString());
    }

    [Fact]
    public void Initializes_the_module_with_the_camel_case_payload()
    {
        using BunitContext context = CreateContext(out _);

        context.Render<VideoPlayer>(p => p.Add(c => c.Recording, Recording("r1", "First")));

        IslandCall init = Assert.Single(context.IslandCalls(Player), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.Equal("r1", payload.GetProperty("recordingId").GetString());
        Assert.Equal("/media/ann/r1/index.m3u8", payload.GetProperty("playlistUrl").GetString());
        Assert.Equal("saved", payload.GetProperty("state").GetString());
        Assert.Equal(3600, payload.GetProperty("durationSec").GetDouble());
        Assert.False(payload.GetProperty("statsOpen").GetBoolean());
        Assert.False(payload.GetProperty("autoplay").GetBoolean());
        Assert.True(payload.GetProperty("theaterAvailable").GetBoolean());
        Assert.Equal(60, payload.GetProperty("chapters")[0].GetProperty("startSeconds").GetDouble());
        Assert.Equal("Main", payload.GetProperty("chapters")[0].GetProperty("title").GetString());
    }

    [Fact]
    public void The_payload_names_the_streamer_and_category_for_the_lock_screen()
    {
        using BunitContext context = CreateContext(out _);

        context.Render<VideoPlayer>(p => p
            .Add(c => c.Recording, Recording("r1", "First"))
            .Add(c => c.StreamerDisplayName, "Ann the Chef"));

        IslandCall init = Assert.Single(context.IslandCalls(Player), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.Equal("Ann the Chef", payload.GetProperty("streamerName").GetString());
        Assert.Equal("ann", payload.GetProperty("streamerLogin").GetString());
        Assert.Equal("Food", payload.GetProperty("category").GetString());
    }

    [Fact]
    public void Without_a_display_name_the_payload_names_the_streamer_by_login()
    {
        using BunitContext context = CreateContext(out _);

        context.Render<VideoPlayer>(p => p.Add(c => c.Recording, Recording("r1", "First")));

        IslandCall init = Assert.Single(context.IslandCalls(Player), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.Equal("ann", payload.GetProperty("streamerName").GetString());
    }

    [Fact]
    public void A_selection_load_carries_the_one_shot_autoplay_flag()
    {
        using BunitContext context = CreateContext(out _);

        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p => p
            .Add(c => c.Recording, Recording("r1", "First"))
            .Add(c => c.Autoplay, true));

        IslandCall init = Assert.Single(context.IslandCalls(Player), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.True(payload.GetProperty("autoplay").GetBoolean());

        // The next recording is a plain navigation: its load carries the flag off again.
        cut.Render(p => p
            .Add(c => c.Recording, Recording("r2", "Second"))
            .Add(c => c.Autoplay, false));

        IslandCall load = Assert.Single(context.IslandCalls(Player), call => call.Verb == "load");
        JsonElement next = load.Json(0);
        Assert.False(next.GetProperty("autoplay").GetBoolean());
    }

    [Fact]
    public void A_custom_chapter_change_updates_the_player_chapters_without_reloading_playback()
    {
        using BunitContext context = CreateContext(out _);
        RecordingView recording = Recording("r1", "First");
        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p => p.Add(c => c.Recording, recording));

        Chapter custom = new(30, "Boss fight", "") { CustomId = 7 };
        cut.Render(p => p.Add(c => c.Recording, recording with
        {
            Chapters = [custom, .. recording.Chapters],
        }));

        Assert.DoesNotContain(context.IslandCalls(Player), call => call.Verb == "load");
        IslandCall update = Assert.Single(context.IslandCalls(Player), call => call.Verb == "update");
        JsonElement payload = update.Json(0);
        Assert.Equal(
            ["Boss fight", "Main"],
            payload.GetProperty("chapters").EnumerateArray().Select(chapter => chapter.GetProperty("title").GetString()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_payload_marks_custom_chapters_and_gates_adding_on_sign_in(bool signedIn)
    {
        using BunitContext context = CreateContext(out _, signedIn);
        RecordingView recording = Recording("r1", "First") with
        {
            Chapters = [new Chapter(60, "Main", "Food"), new Chapter(90, "Boss", "") { CustomId = 3 }],
        };

        context.Render<VideoPlayer>(p => p.Add(c => c.Recording, recording));

        IslandCall init = Assert.Single(context.IslandCalls(Player), call => call.Verb == "boot");
        JsonElement payload = init.Json(1);
        Assert.Equal(signedIn, payload.GetProperty("canAddChapter").GetBoolean());
        Assert.Equal(
            [false, true],
            payload.GetProperty("chapters").EnumerateArray().Select(chapter => chapter.GetProperty("custom").GetBoolean()));
    }

    [Fact]
    public void Signing_in_shows_add_chapter_without_a_reload()
    {
        using BunitContext context = CreateContext(out _, out BunitAuthorizationContext auth);
        RecordingView recording = Recording("r1", "First");
        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p => p.Add(c => c.Recording, recording));

        auth.SetAuthorized("mock_admin");

        cut.WaitForAssertion(() =>
        {
            IslandCall call = Assert.Single(
                context.IslandCalls(Player), invocation => invocation.Verb == "setCanAddChapter");
            Assert.True(Assert.IsType<bool>(call.Arguments[0]));
        });
        Assert.DoesNotContain(context.IslandCalls(Player), invocation => invocation.Verb is "load" or "update");
    }

    [Fact]
    public void The_add_chapter_popover_starts_hidden_inside_the_player_frame()
    {
        using BunitContext context = CreateContext(out _, signedIn: true);

        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p => p.Add(c => c.Recording, Recording("r1", "First")));

        // The module reveals the button for admins; it names the B shortcut and sits beside Statistics.
        var button = cut.Find("[data-sk='add-chapter']");
        Assert.True(button.HasAttribute("hidden"));
        Assert.Equal("Add chapter", button.GetAttribute("aria-label"));
        Assert.Equal("B", button.GetAttribute("aria-keyshortcuts"));
        Assert.Equal("stats", button.NextElementSibling?.GetAttribute("data-sk"));

        // Inside [data-sk-player], so theater and fullscreen (which show the player) keep it visible.
        var popover = cut.Find("[data-sk-player] > form[data-sk='chapter-popover']");
        Assert.True(popover.HasAttribute("hidden"));
        Assert.False(popover.HasAttribute("role"));
        var input = cut.Find("[data-sk='chapter-popover-input']");
        Assert.Equal("Chapter title", input.GetAttribute("aria-label"));
        Assert.Equal("120", input.GetAttribute("maxlength"));
        var error = cut.Find("[data-sk='chapter-popover-error']");
        Assert.Equal("alert", error.GetAttribute("role"));
        Assert.Equal(ChapterEdits.Failed, error.GetAttribute("data-failed-message"));
        Assert.Equal("submit", cut.Find("[data-sk='chapter-popover-save']").GetAttribute("type"));
    }

    [Fact]
    public async Task AddChapter_saves_through_the_admin_seam_as_the_signed_in_user()
    {
        using BunitContext context = CreateContext(out _, signedIn: true);
        var admin = (TestRecordingAdmin)context.Services.GetRequiredService<IRecordingAdmin>();
        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p => p.Add(c => c.Recording, Recording("r1", "First")));

        string? error = await cut.InvokeAsync(() => cut.Instance.AddChapter("r1", 83, "Chapter at 1:23"));

        Assert.Null(error);
        var add = Assert.Single(admin.ChapterAdds);
        Assert.Equal(("r1", 83d, "Chapter at 1:23"), (add.RecordingId, add.PositionSeconds, add.Title));
        Assert.True(add.User.Identity?.IsAuthenticated);
    }

    [Fact]
    public async Task AddChapter_answers_with_the_inline_error_and_never_stores_a_blank_title()
    {
        using BunitContext context = CreateContext(out _, signedIn: true);
        var admin = (TestRecordingAdmin)context.Services.GetRequiredService<IRecordingAdmin>();
        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p => p.Add(c => c.Recording, Recording("r1", "First")));

        Assert.Equal(ChapterEdits.TitleRule, await cut.InvokeAsync(() => cut.Instance.AddChapter("r1", 5, "   ")));
        Assert.Empty(admin.ChapterAdds);

        admin.ChapterFailure = new KeyNotFoundException("gone");
        Assert.Equal(ChapterEdits.NotFound, await cut.InvokeAsync(() => cut.Instance.AddChapter("r1", 5, "Boss")));
        admin.ChapterFailure = new InvalidOperationException("store down");
        Assert.Equal(ChapterEdits.Failed, await cut.InvokeAsync(() => cut.Instance.AddChapter("r1", 5, "Boss")));
    }

    [Fact]
    public void Below_md_theater_availability_reaches_the_module_without_a_reload()
    {
        using BunitContext context = CreateContext(out _);
        RecordingView recording = Recording("r1", "First");
        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p =>
            p.Add(c => c.Recording, recording));

        cut.Render(p =>
        {
            p.Add(c => c.Recording, recording);
            p.Add(c => c.TheaterAvailable, false);
        });

        IslandCall call = Assert.Single(
            context.IslandCalls(Player), invocation => invocation.Verb == "setTheaterAvailable");
        Assert.False(Assert.IsType<bool>(call.Arguments[0]));
        Assert.DoesNotContain(context.IslandCalls(Player), invocation => invocation.Verb == "load");
    }

    [Fact]
    public void The_stats_button_reflects_the_initial_ui_preference()
    {
        using BunitContext context = CreateContext(out _);

        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p =>
        {
            p.Add(c => c.Recording, Recording("r1", "First"));
            p.Add(c => c.StatsOpen, true);
        });

        Assert.Equal("true", cut.Find("[data-sk='stats']").GetAttribute("aria-pressed"));
        Assert.Equal("Statistics", cut.Find("[data-sk='stats']").GetAttribute("aria-label"));
        Assert.Equal("I", cut.Find("[data-sk='stats']").GetAttribute("aria-keyshortcuts"));
        // The overlay is inside the frame that goes fullscreen, before the control bar.
        var overlay = cut.Find("[data-sk-player] > [data-sk-stats]");
        Assert.Equal("overlay", overlay.GetAttribute("data-chrome"));
        Assert.Equal("bottom-bar", overlay.NextElementSibling?.GetAttribute("data-sk"));
    }

    [Fact]
    public async Task The_player_stats_button_persists_through_ui_preferences()
    {
        using BunitContext context = CreateContext(out _);
        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p =>
            p.Add(c => c.Recording, Recording("r1", "First")));

        await cut.InvokeAsync(() => cut.Instance.SetStatsOpen(true));

        UiPreferences preferences = context.Services.GetRequiredService<UiPreferences>();
        Assert.True(preferences.StatsOpen);
        Assert.Contains(
            context.JSInterop.Invocations,
            invocation => invocation.Identifier == "skPrefs.writeUi");
    }

    [Fact]
    public void A_new_recording_loads_a_new_view_updates_and_an_unchanged_one_does_nothing()
    {
        using BunitContext context = CreateContext(out _);
        RecordingView first = Recording("r1", "First");
        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p => p.Add(c => c.Recording, first));

        cut.Render(p => p.Add(c => c.Recording, first));
        Assert.DoesNotContain(context.IslandCalls(Player), call => call.Verb is "load" or "update");

        cut.Render(p => p.Add(c => c.Recording, first with { Title = "Renamed" }));
        Assert.Single(context.IslandCalls(Player), call => call.Verb == "update");

        cut.Render(p => p.Add(c => c.Recording, Recording("r2", "Second")));
        Assert.Single(context.IslandCalls(Player), call => call.Verb == "load");

        // The markup rendered once: Blazor never overwrites what the module owns.
        Assert.Equal("First", cut.Find("[data-sk='title']").TextContent);
    }

    [Fact]
    public async Task The_player_attaches_its_seek_bridge_and_detaches_on_dispose()
    {
        using BunitContext context = CreateContext(out _);
        var bridge = context.Services.GetRequiredService<PlayerBridge>();
        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p =>
            p.Add(c => c.Recording, Recording("r1", "First")));

        Assert.True(bridge.IsReady);

        await cut.Instance.DisposeAsync();

        Assert.False(bridge.IsReady);
    }

    [Fact]
    public async Task Disposing_during_init_never_attaches_the_bridge_or_seeks_the_module()
    {
        using BunitContext context = CreateContext(out _);
        var runtime = new BlockingJsRuntime();
        context.Services.AddSingleton<IJSRuntime>(runtime);
        var bridge = context.Services.GetRequiredService<PlayerBridge>();
        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p =>
            p.Add(c => c.Recording, Recording("r1", "First")));

        await runtime.InitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(bridge.IsReady);

        await cut.Instance.DisposeAsync();

        Assert.True(runtime.Disposed);
        Assert.False(bridge.IsReady);

        // Release the boot on the renderer so its continuation runs after disposal.
        await cut.InvokeAsync(() => runtime.ReleaseInit.TrySetResult(true));
        await cut.InvokeAsync(() => { });

        Assert.False(bridge.IsReady);
        await bridge.SeekAsync(12);
        Assert.Equal(0, runtime.SeekCalls);
    }

    [Fact]
    public async Task Theater_follows_ui_preferences_both_ways()
    {
        using BunitContext context = CreateContext(out _);
        UiPreferences preferences = context.Services.GetRequiredService<UiPreferences>();
        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(
            p => p.Add(c => c.Recording, Recording("r1", "First")));
        Assert.Equal("false", cut.Find("[data-sk='theater']").GetAttribute("aria-pressed"));

        await cut.InvokeAsync(() => cut.Instance.SetTheater(true));
        Assert.True(preferences.Theater);
        cut.WaitForAssertion(() => Assert.Contains(context.IslandCalls(Player),
            call => call.Verb == "setTheater" && Equals(call.Arguments[0], true)));

        await cut.InvokeAsync(() => preferences.SetTheater(false));
        cut.WaitForAssertion(() => Assert.Contains(context.IslandCalls(Player),
            call => call.Verb == "setTheater" && Equals(call.Arguments[0], false)));
    }

    [Fact]
    public async Task Progress_calls_reach_the_store_for_the_recording_they_name()
    {
        using BunitContext context = CreateContext(out _);
        var store = (TestViewingStore)context.Services.GetRequiredService<IViewingStore>();
        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(
            p => p.Add(c => c.Recording, Recording("r1", "First")));

        await cut.InvokeAsync(() => cut.Instance.SaveProgress("r1", 42.5));
        Assert.Equal(42.5, store.ResumePosition(Viewer.SignedOut, "r1"));

        await cut.InvokeAsync(() => cut.Instance.ClearProgress("r1"));
        Assert.Null(store.ResumePosition(Viewer.SignedOut, "r1"));
        Assert.Equal([(Viewer.SignedOut, "r1")], store.Cleared);

        await cut.InvokeAsync(() => cut.Instance.ReachedEnd("r1", 119.5));
        Assert.Equal([(Viewer.SignedOut, "r1", 119.5)], store.Ends);
    }

    [Fact]
    public async Task Dispose_releases_the_module()
    {
        using BunitContext context = CreateContext(out _);
        IRenderedComponent<VideoPlayer> cut = context.Render<VideoPlayer>(p =>
            p.Add(c => c.Recording, Recording("r1", "First")));

        await cut.Instance.DisposeAsync();

        Assert.Contains(context.IslandCalls(Player), call => call.Verb == "dispose");
    }

    private static BunitContext CreateContext(out BunitJSModuleInterop module, bool signedIn = false) =>
        CreateContext(out module, out _, signedIn);

    private static BunitContext CreateContext(
        out BunitJSModuleInterop module,
        out BunitAuthorizationContext auth,
        bool signedIn = false)
    {
        var context = new BunitContext();
        module = context.Setup();
        context.Services.AddStreamKeeprMudServices();
        context.Services.AddLogging();
        context.Services.AddSingleton<IClientStateStore>(new TestClientStateStore());
        context.Services.AddScoped<UiPreferences>();
        context.Services.AddScoped<ViewerPanelState>();
        context.Services.AddScoped<PlayerBridge>();
        context.Services.AddSingleton<IViewingStore>(new TestViewingStore());
        context.Services.AddScoped<CurrentViewer>();
        context.Services.AddSingleton<IRecordingAdmin>(new TestRecordingAdmin());
        context.Services.AddSingleton<IAudioOnlyAvailability>(new TestAudioOnlyAvailability());
        auth = context.AddAuthorization();
        if (signedIn)
            auth.SetAuthorized("mock_admin");
        else
            auth.SetNotAuthorized();
        return context;
    }

    internal static RecordingView Recording(string id, string title, string streamId = "431290118") =>
        new(id, "ann", title, "Food", Now.AddHours(-2), Now.AddHours(-1), 3600,
            RecordingState.Saved, 8, 1, 1024, $"/thumbs/{id}.jpg", $"/media/ann/{id}/index.m3u8",
            null, [new Chapter(60, "Main", "Food")], StreamId: streamId);

    private sealed class BlockingJsRuntime : IJSRuntime
    {
        public int SeekCalls { get; private set; }

        public bool Disposed { get; private set; }

        /// <summary>Completes when the player island's boot reaches the runtime.</summary>
        public TaskCompletionSource<bool> InitStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes to let the blocked boot finish.</summary>
        public TaskCompletionSource<bool> ReleaseInit { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args)
        {
            // The seam imports the registry once, then calls on that reference.
            if (identifier == "import")
                return ValueTask.FromResult((TValue)(object)new BlockingModule(this));

            string island = args is { Length: > 0 } ? (string)args[0]! : string.Empty;
            if (identifier == "boot")
            {
                if (island != "player")
                    return ValueTask.FromResult(default(TValue)!);

                InitStarted.TrySetResult(true);
                return new ValueTask<TValue>(WaitForReleaseAsync<TValue>());
            }

            if (identifier == "dispose")
            {
                Disposed = true;
                return ValueTask.FromResult(default(TValue)!);
            }

            if (identifier == "call" && args is { Length: > 2 } && (string)args[2]! == "seek")
                SeekCalls++;

            return ValueTask.FromResult(default(TValue)!);
        }

        private async Task<TValue> WaitForReleaseAsync<TValue>()
        {
            await ReleaseInit.Task;
            return default!;
        }

        /// <summary>The imported registry: every island call reaches the blocked runtime.</summary>
        private sealed class BlockingModule(BlockingJsRuntime runtime) : IJSObjectReference
        {
            public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
                runtime.InvokeAsync<TValue>(identifier, args);

            public ValueTask<TValue> InvokeAsync<TValue>(
                string identifier, CancellationToken cancellationToken, object?[]? args) =>
                runtime.InvokeAsync<TValue>(identifier, cancellationToken, args);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
