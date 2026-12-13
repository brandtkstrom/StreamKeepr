using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Web;
using Microsoft.Playwright;

namespace StreamKeepr.E2E;

[Collection(MockAppCollection.Name)]
[CaptureFailure]
[Trait("Category", "E2E")]
public sealed class ChatJourneyTests(MockAppFixture app)
{
    // Design system: the chat drawer's header is 64px and its Close control a 40px button.
    private const double HeaderHeight = 64;
    private const double CloseSize = 40;

    [Fact]
    public async Task Opens_the_chat_pane_seeks_and_persists_the_open_state()
    {
        await using Journey session =
            await LibraryJourneyTests.OpenAsync(app);
        IPage page = session.Page;

        ILocator saved = (await LibraryHooks.RowAsync(page, LibraryHooks.SavedRow));
        string id = (await saved.GetAttributeAsync("data-recording-id"))!;
        await session.OpenRecordingAsync(saved);

        await page.Locator("[data-sk-player] [data-sk='chat']").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-sk-chat]').dataset.open === 'true'");

        ILocator seek = page.Locator("[data-sk='seek']");
        await seek.FocusAsync();
        await page.Keyboard.PressAsync("Home");
        for (int i = 0; i < 4; i++)
            await page.Keyboard.PressAsync("ArrowRight");

        await page.Locator("[data-sk='chat-log']").GetByText("Welcome to the Mock stream")
            .WaitForAsync(new() { Timeout = 20_000 });

        await session.ReloadAsync();
        await page.Locator("[data-sk='seek'][aria-disabled='false']")
            .WaitForAsync(new() { Timeout = 20_000 });
        Assert.Equal("true", await page.Locator("[data-sk-chat]").GetAttributeAsync("data-open"));
        Assert.Equal("true", await page.Locator("[data-sk-player] [data-sk='chat']")
            .GetAttributeAsync("aria-pressed"));
    }

    [Fact]
    public async Task The_scrollbar_hides_while_following_and_shows_on_scroll_intent_or_behind()
    {
        await using Journey session = await LibraryJourneyTests.OpenAsync(app);
        IPage page = session.Page;
        ILocator log = await OpenSavedChatAsync(session, page);

        // The pane follows the newest row, so the bar is painted transparent: it keeps its
        // gutter (no reflow) but cannot be seen. The contract fixes that mechanism.
        await Assertions.Expect(log).ToHaveAttributeAsync("data-scrollbar", "hidden");
        Assert.Equal(Transparent, await ThumbColourAsync(log));

        // A press on the log itself is the viewer's scroll intent: the bar paints at once.
        // (4, 4) is inside the log's padding, so the log is the target, not a row.
        await log.ClickAsync(new() { Position = new() { X = 4, Y = 4 } });
        await Assertions.Expect(log).ToHaveAttributeAsync("data-scrollbar", "visible");
        Assert.NotEqual(Transparent, await ThumbColourAsync(log));

        // Still following with no further input, it hides again after the idle delay.
        await Assertions.Expect(log).ToHaveAttributeAsync("data-scrollbar", "hidden",
            new() { Timeout = 5_000 });
        Assert.Equal(Transparent, await ThumbColourAsync(log));

        // Make the seeded chat overflow so there is somewhere to scroll.
        await log.EvaluateAsync("log => { log.style.maxHeight = '48px'; }");
        await page.WaitForFunctionAsync(
            "() => { const l = document.querySelector('[data-sk=chat-log]'); return l.scrollHeight > l.clientHeight + 24; }",
            null, new() { Timeout = 5_000 });

        // Back at the newest row by keyboard (End is not scroll intent), the bar hides once the
        // idle delay passes.
        await log.FocusAsync();
        await page.Keyboard.PressAsync("End");
        await page.WaitForFunctionAsync(
            "() => { const l = document.querySelector('[data-sk=chat-log]'); return l.scrollTop > 0 && l.scrollTop + l.clientHeight >= l.scrollHeight - 1; }",
            null, new() { Timeout = 5_000 });
        await Assertions.Expect(log).ToHaveAttributeAsync("data-scrollbar", "hidden",
            new() { Timeout = 5_000 });

        // A hidden bar does not stop the keyboard: PageUp moves the log, and leaving the newest
        // row shows the bar, which stays while chat is behind.
        double before = await log.EvaluateAsync<double>("l => l.scrollTop");
        await page.Keyboard.PressAsync("PageUp");
        await page.WaitForFunctionAsync(
            "before => document.querySelector('[data-sk=chat-log]').scrollTop < before",
            before, new() { Timeout = 5_000 });
        await Assertions.Expect(page.Locator("[data-sk='chat-jump']")).ToBeVisibleAsync(
            new() { Timeout = 5_000 });
        await Assertions.Expect(log).ToHaveAttributeAsync("data-scrollbar", "visible");
        await page.WaitForTimeoutAsync(1_200);
        Assert.Equal("visible", await log.GetAttributeAsync("data-scrollbar"));
        Assert.NotEqual(Transparent, await ThumbColourAsync(log));

        // "Jump to current time" hides it at once, with no idle delay.
        await page.Locator("[data-sk='chat-jump']").ClickAsync();
        Assert.Equal("hidden", await log.GetAttributeAsync("data-scrollbar"));
        Assert.Equal(Transparent, await ThumbColourAsync(log));
    }

    [Fact]
    public async Task The_player_chat_button_mirrors_C_and_the_streamer_speaks_in_the_channel_colour()
    {
        await using Journey session =
            await LibraryJourneyTests.OpenAsync(app);
        IPage page = session.Page;

        ILocator saved = (await LibraryHooks.RowAsync(page, LibraryHooks.SavedRow));
        string id = (await saved.GetAttributeAsync("data-recording-id"))!;
        await session.OpenRecordingAsync(saved);

        ILocator pane = page.Locator("[data-sk-chat]");
        ILocator chat = page.Locator("[data-sk-player]").GetByRole(AriaRole.Button, new() { Name = "Chat", Exact = true });
        await chat.WaitForAsync();
        Assert.Equal("C", await chat.GetAttributeAsync("aria-keyshortcuts"));
        string opened = (await pane.GetAttributeAsync("data-open"))!;
        Assert.Equal(opened, await chat.GetAttributeAsync("aria-pressed"));

        // The player's button and the C key make the same request, and the button mirrors both.
        await chat.ClickAsync();
        string toggled = opened == "true" ? "false" : "true";
        await Assertions.Expect(pane).ToHaveAttributeAsync("data-open", toggled);
        Assert.Equal(toggled, await chat.GetAttributeAsync("aria-pressed"));
        await page.Keyboard.PressAsync("c");
        await Assertions.Expect(pane).ToHaveAttributeAsync("data-open", opened);
        Assert.Equal(opened, await chat.GetAttributeAsync("aria-pressed"));
        if (opened != "true")
            await chat.ClickAsync();
        await Assertions.Expect(pane).ToHaveAttributeAsync("data-open", "true");

        ILocator seek = page.Locator("[data-sk='seek']");
        await seek.FocusAsync();
        await page.Keyboard.PressAsync("Home");
        for (int i = 0; i < 4; i++)
            await page.Keyboard.PressAsync("ArrowRight");
        ILocator streamer = page.Locator("[data-sk='chat-log'] [data-message-id='seed-streamer'] [data-chat-name]");
        await streamer.WaitForAsync(new() { Timeout = 20_000 });

        // Chat gets its colour from .NET in the pane payload and the drawer from its avatar;
        // the streamer's name must show the same channel colour the drawer shows.
        ChannelColours colours = await page.EvaluateAsync<ChannelColours>(
            """
            id => {
              const name = document.querySelector("[data-message-id='seed-streamer'] [data-chat-name]");
              // The watched channel's option carries data-current.
              const avatar = document.querySelector('nav[aria-label=Library] [data-library-channel][data-current="true"] [data-channel-color]');
              return {
                chat: name.dataset.channelColor ?? '',
                drawer: avatar.dataset.channelColor,
                shown: getComputedStyle(name).color,
              };
            }
            """, id);
        Assert.Equal(colours.Drawer, colours.Chat);
        Assert.Equal(await TokenColourAsync(page, $"--channel-{colours.Drawer}"), colours.Shown);

        // Keyboard focus rings: player-accent inside the player, primary in the chat island.
        await page.Keyboard.PressAsync("Shift+Tab");
        await chat.FocusAsync();
        Assert.Equal(await TokenColourAsync(page, "--player-accent"), await RingAsync(chat));
        await page.Locator("[data-sk='chat-log']").FocusAsync();
        Assert.Equal(await TokenColourAsync(page, "--primary"), await RingAsync(page.Locator("[data-sk='chat-log']")));

        await new LibraryJourneyTests(app).AssertAxeCleanAsync(page, "player-chat");
    }

    [Fact]
    public async Task The_drawer_header_closes_persists_and_returns_focus_to_the_player()
    {
        await using Journey session =
            await LibraryJourneyTests.OpenAsync(app);
        IPage page = session.Page;

        ILocator saved = (await LibraryHooks.RowAsync(page, LibraryHooks.SavedRow));
        await session.OpenRecordingAsync(saved);

        ILocator pane = await OpenDrawerAsync(page);

        // The header is 64px and ends with a 40px Close control named "Close chat".
        ILocator head = page.Locator("[data-sk-chat] > header");
        Assert.Equal(HeaderHeight, Math.Round((await head.BoundingBoxAsync())!.Height));
        ILocator close = page.GetByRole(AriaRole.Button, new() { Name = "Close chat", Exact = true });
        await close.WaitForAsync();
        LocatorBoundingBoxResult closeBox = (await close.BoundingBoxAsync())!;
        Assert.Equal(CloseSize, Math.Round(closeBox.Width));
        Assert.Equal(CloseSize, Math.Round(closeBox.Height));

        // Focus elsewhere first: the Close control must return focus to the Chat button.
        await page.Locator("[data-sk='seek']").FocusAsync();
        await close.ClickAsync();
        await Assertions.Expect(pane).ToHaveAttributeAsync("data-open", "false");
        Assert.True(await FocusedIsChatButtonAsync(page),
            "closing from the header returns focus to the player's Chat button");

        // The sk-ui cookie is written asynchronously; wait for the closed state before reloading.
        await page.WaitForFunctionAsync(
            """() => decodeURIComponent(document.cookie).includes('"chat":false')""");

        await session.ReloadAsync();
        await page.Locator("[data-sk='seek'][aria-disabled='false']")
            .WaitForAsync(new() { Timeout = 20_000 });
        Assert.Equal("false", await page.Locator("[data-sk-chat]").GetAttributeAsync("data-open"));
    }

    [Fact]
    public async Task Escape_closes_the_drawer_only_when_nothing_else_owns_it()
    {
        await using Journey session =
            await LibraryJourneyTests.OpenAsync(app);
        IPage page = session.Page;

        ILocator saved = (await LibraryHooks.RowAsync(page, LibraryHooks.SavedRow));
        await session.OpenRecordingAsync(saved);

        ILocator pane = await OpenDrawerAsync(page);

        // With the library open, Escape closes the library and leaves chat open.
        ILocator drawer = page.Locator(LibraryHooks.Drawer);
        await page.Locator("[data-drawer-toggle]").ClickAsync();
        await LibraryJourneyTests.Expect(
            async () => await drawer.GetAttributeAsync("data-drawer") == "expanded" ? 1 : 0, 1);
        await page.Locator("[data-sk='chat-log']").FocusAsync();
        await page.Keyboard.PressAsync("Escape");
        await LibraryJourneyTests.Expect(
            async () => await drawer.GetAttributeAsync("data-drawer") == "rail" ? 1 : 0, 1);
        await Assertions.Expect(pane).ToHaveAttributeAsync("data-open", "true");

        // With nothing else open, Escape closes the drawer and returns focus from inside it.
        await page.Locator("[data-sk='chat-log']").FocusAsync();
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(pane).ToHaveAttributeAsync("data-open", "false");
        Assert.True(await FocusedIsChatButtonAsync(page),
            "Escape from inside the drawer returns focus to the player's Chat button");
    }

    private static Task<bool> FocusedIsChatButtonAsync(IPage page) =>
        page.EvaluateAsync<bool>(
            """() => document.activeElement === document.querySelector("[data-sk-player] [data-sk='chat']")""");

    /// <summary>Opens the watch recording's chat drawer with the player's Chat button.</summary>
    private static async Task<ILocator> OpenDrawerAsync(IPage page)
    {
        ILocator pane = page.Locator("[data-sk-chat]");
        ILocator chat = page.Locator("[data-sk-player]")
            .GetByRole(AriaRole.Button, new() { Name = "Chat", Exact = true });
        await chat.WaitForAsync();
        if (await pane.GetAttributeAsync("data-open") != "true")
            await chat.ClickAsync();
        await Assertions.Expect(pane).ToHaveAttributeAsync("data-open", "true");
        return pane;
    }

    private static async Task SeekToChatAsync(IPage page)
    {
        await page.Locator("[data-sk='seek'][aria-disabled='false']")
            .WaitForAsync(new() { Timeout = 20_000 });
        ILocator seek = page.Locator("[data-sk='seek']");
        await seek.FocusAsync();
        await page.Keyboard.PressAsync("Home");
        for (int i = 0; i < 4; i++)
            await page.Keyboard.PressAsync("ArrowRight");
    }

    /// <summary>
    /// Opens the saved recording, shows chat, seeks to where the seeded chat is, and returns the
    /// log once its first message has rendered.
    /// </summary>
    private static async Task<ILocator> OpenSavedChatAsync(Journey session, IPage page)
    {
        ILocator saved = await LibraryHooks.RowAsync(page, LibraryHooks.SavedRow);
        await session.OpenRecordingAsync(saved);
        ILocator pane = page.Locator("[data-sk-chat]");
        if (await pane.GetAttributeAsync("data-open") != "true")
            await page.Locator("[data-sk-player] [data-sk='chat']").ClickAsync();

        await SeekToChatAsync(page);

        ILocator log = page.Locator("[data-sk='chat-log']");
        await log.GetByText("Welcome to the Mock stream").WaitForAsync(new() { Timeout = 20_000 });
        return log;
    }

    [Fact]
    public async Task Polls_live_chat_while_a_growing_capture_plays()
    {
        await using Journey session =
            await LibraryJourneyTests.OpenAsync(app);
        IPage page = session.Page;
        int chatRequests = 0;
        page.Request += (_, request) =>
        {
            if (request.Url.Contains("/chat?", StringComparison.Ordinal))
                Interlocked.Increment(ref chatRequests);
        };

        ILocator growing = (await LibraryHooks.RowAsync(page, LibraryHooks.Row, "Community day"));
        string id = (await growing.GetAttributeAsync("data-recording-id"))!;
        await session.OpenRecordingAsync(growing);
        await page.Locator("[data-sk='live']").WaitForAsync(
            new() { State = WaitForSelectorState.Visible, Timeout = 30_000 });

        ILocator pane = page.Locator("[data-sk-chat]");
        if (await pane.GetAttributeAsync("data-open") != "true")
            await page.Locator("[data-sk-player] [data-sk='chat']").ClickAsync();
        await page.Locator("[data-sk='live']").ClickAsync();
        await page.Locator("[data-sk='video']").EvaluateAsync(
            "v => { v.muted = true; return v.play(); }");

        // The Mock source writes a message every 0.5 s near the live edge.
        await page.Locator("[data-sk='chat-log'] [data-message-id]").First
            .WaitForAsync(new() { Timeout = 30_000 });
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-sk=chat-state]').dataset.state === 'live'");
        int before = Volatile.Read(ref chatRequests);
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref chatRequests) <= before)
        {
            Assert.True(DateTime.UtcNow < deadline, "the pane polls while live");
            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task Live_chat_scrolls_inside_a_full_height_column_without_a_footer_at_the_bottom()
    {
        await using Journey session =
            await LibraryJourneyTests.OpenAsync(app);
        IPage page = session.Page;

        ILocator growing = (await LibraryHooks.RowAsync(page, LibraryHooks.Row, "Community day"));
        await session.OpenRecordingAsync(growing);
        await page.Locator("[data-sk='live']").WaitForAsync(
            new() { State = WaitForSelectorState.Visible, Timeout = 30_000 });

        ILocator pane = page.Locator("[data-sk-chat]");
        if (await pane.GetAttributeAsync("data-open") != "true")
            await page.Locator("[data-sk-player] [data-sk='chat']").ClickAsync();
        await page.Locator("[data-sk='live']").ClickAsync();
        await page.Locator("[data-sk='video']").EvaluateAsync(
            "v => { v.muted = true; return v.play(); }");

        // Wait until the rendered rows are taller than the log, so it must overflow, and the
        // follow scroll has brought the newest row into view.
        await page.WaitForFunctionAsync(
            """
            () => {
              const log = document.querySelector('[data-sk=chat-log]');
              const rows = [...log.querySelectorAll('[data-message-id]')];
              const total = rows.reduce((sum, row) => sum + row.getBoundingClientRect().height, 0);
              return total > log.clientHeight &&
                rows[rows.length - 1].getBoundingClientRect().bottom <= log.getBoundingClientRect().bottom + 1;
            }
            """,
            null,
            new() { Timeout = 45_000 });

        LiveLayout layout = await page.EvaluateAsync<LiveLayout>(
            """
            () => {
              const pane = document.querySelector('[data-sk-chat]').getBoundingClientRect();
              const player = document.querySelector('[data-sk-player]').getBoundingClientRect();
              const main = document.querySelector('main').getBoundingClientRect();
              const log = document.querySelector('[data-sk=chat-log]');
              const rows = log.querySelectorAll('[data-message-id]');
              const last = rows[rows.length - 1].getBoundingClientRect();
              const logBox = log.getBoundingClientRect();
              return {
                paneHeight: pane.height,
                playerHeight: player.height,
                paneBottom: pane.bottom,
                playerBottom: player.bottom,
                viewBottom: main.bottom,
                scrollable: log.scrollHeight > log.clientHeight,
                lastRowBottom: last.bottom,
                logBottom: logBox.bottom,
              };
            }
            """);

        // The pane is the view's height (design system: AppShell, chat as a full-height column)
        // instead of growing with its content, so it stays inside the view.
        Assert.True(layout.PaneHeight > layout.PlayerHeight,
            $"chat pane {layout.PaneHeight}px is no taller than the player {layout.PlayerHeight}px");
        Assert.True(layout.PaneBottom <= layout.ViewBottom + 1,
            $"chat pane bottom {layout.PaneBottom}px is below the view {layout.ViewBottom}px");
        Assert.True(layout.Scrollable, "the chat log scrolls once it overflows");
        // Following the live edge keeps the newest row in view at the bottom of the log, and
        // there is no footer to reserve space while the viewer is at the current time.
        Assert.True(layout.LastRowBottom <= layout.LogBottom + 1,
            $"newest row bottom {layout.LastRowBottom}px is below the log {layout.LogBottom}px");
        Assert.Equal(0, await page.Locator("[data-sk='chat-footer']").CountAsync());
    }

    [Fact]
    public async Task Pause_scroll_up_and_resume_returns_chat_to_the_playhead()
    {
        await using Journey session =
            await LibraryJourneyTests.OpenAsync(app);
        IPage page = session.Page;

        ILocator growing = (await LibraryHooks.RowAsync(page, LibraryHooks.Row, "Community day"));
        await session.OpenRecordingAsync(growing);
        await page.Locator("[data-sk='live']").WaitForAsync(
            new() { State = WaitForSelectorState.Visible, Timeout = 30_000 });

        ILocator pane = page.Locator("[data-sk-chat]");
        if (await pane.GetAttributeAsync("data-open") != "true")
            await page.Locator("[data-sk-player] [data-sk='chat']").ClickAsync();
        await page.Locator("[data-sk='live']").ClickAsync();
        ILocator video = page.Locator("[data-sk='video']");
        await video.EvaluateAsync("v => { v.muted = true; return v.play(); }");

        // Overflow the log and follow the newest row before pausing.
        await page.WaitForFunctionAsync(
            """
            () => {
              const log = document.querySelector('[data-sk=chat-log]');
              const rows = [...log.querySelectorAll('[data-message-id]')];
              const total = rows.reduce((sum, row) => sum + row.getBoundingClientRect().height, 0);
              return total > log.clientHeight &&
                rows[rows.length - 1].getBoundingClientRect().bottom <= log.getBoundingClientRect().bottom + 1;
            }
            """,
            null,
            new() { Timeout = 45_000 });

        await video.EvaluateAsync("v => v.pause()");
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-sk=video]').paused === true");
        // The pause event drives the chat's previous-paused state; wait until the player has
        // rendered it before the scroll, so the resume cannot be mistaken for a normal tick.
        await page.Locator("[data-sk-player] [data-sk='play'][aria-label='Play']")
            .WaitForAsync(new() { Timeout = 5_000 });

        // The wheel intent stops any glide; the scroll then reads as the viewer leaving.
        await page.Locator("[data-sk='chat-log']").EvaluateAsync(
            """
            (log) => {
              log.dispatchEvent(new WheelEvent('wheel', { deltaY: -100, bubbles: true }));
              log.scrollTop = 0;
              log.dispatchEvent(new Event('scroll'));
            }
            """);

        ILocator footer = page.Locator("[data-sk='chat-footer']");
        await footer.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 });
        Assert.Equal("Jump to current time", (await footer.InnerTextAsync()).Trim());
        bool centered = await footer.EvaluateAsync<bool>(
            """
            (footer) => {
              const button = footer.querySelector('[data-sk=chat-jump]');
              const f = footer.getBoundingClientRect();
              const b = button.getBoundingClientRect();
              return Math.abs((b.left + b.right) / 2 - (f.left + f.right) / 2) <= 1;
            }
            """);
        Assert.True(centered, "the jump control is centered in the footer");

        await video.EvaluateAsync("v => { v.muted = true; return v.play(); }");
        await page.WaitForFunctionAsync(
            """
            () => {
              const log = document.querySelector('[data-sk=chat-log]');
              const rows = [...log.querySelectorAll('[data-message-id]')];
              const last = rows[rows.length - 1];
              return !document.querySelector('[data-sk=chat-footer]') &&
                log.scrollTop + log.clientHeight >= log.scrollHeight - 1 &&
                last.getBoundingClientRect().bottom <= log.getBoundingClientRect().bottom + 1;
            }
            """,
            null,
            new() { Timeout = 10_000 });

        await new LibraryJourneyTests(app).AssertAxeCleanAsync(page, "chat-resume");
    }

    [Fact]
    public async Task Short_chat_is_anchored_to_the_bottom_of_the_log()
    {
        await using Journey session =
            await LibraryJourneyTests.OpenAsync(app);
        IPage page = session.Page;

        ILocator saved = (await LibraryHooks.RowAsync(page, LibraryHooks.SavedRow));
        string id = (await saved.GetAttributeAsync("data-recording-id"))!;
        await session.OpenRecordingAsync(saved);

        ILocator pane = page.Locator("[data-sk-chat]");
        if (await pane.GetAttributeAsync("data-open") != "true")
            await page.Locator("[data-sk-player] [data-sk='chat']").ClickAsync();

        ILocator seek = page.Locator("[data-sk='seek']");
        await seek.FocusAsync();
        await page.Keyboard.PressAsync("Home");
        for (int i = 0; i < 4; i++)
            await page.Keyboard.PressAsync("ArrowRight");
        await page.Locator("[data-sk='chat-log']").GetByText("Welcome to the Mock stream")
            .WaitForAsync(new() { Timeout = 20_000 });

        // The message text can be on screen while a seek refresh has already torn down the rows it
        // came from, so measuring waits for the rows the measurement actually indexes.
        await page.WaitForFunctionAsync(
            "() => document.querySelectorAll('[data-sk=chat-log] [data-message-id]').length > 0");

        ShortLayout layout = await page.EvaluateAsync<ShortLayout>(
            """
            () => {
              const log = document.querySelector('[data-sk=chat-log]');
              const rows = log.querySelectorAll('[data-message-id]');
              const style = getComputedStyle(log);
              const box = log.getBoundingClientRect();
              return {
                overflowing: log.scrollHeight > log.clientHeight,
                firstRowTop: rows[0].getBoundingClientRect().top,
                lastRowBottom: rows[rows.length - 1].getBoundingClientRect().bottom,
                contentTop: box.top + parseFloat(style.paddingTop),
                contentBottom: box.bottom - parseFloat(style.paddingBottom),
              };
            }
            """);

        Assert.False(layout.Overflowing, "the seeded window should be shorter than the log");
        // Chat grows upward from the footer, like a live chat, instead of hanging from the top.
        Assert.True(Math.Abs(layout.ContentBottom - layout.LastRowBottom) <= 1,
            $"newest row ends at {layout.LastRowBottom}px, log content ends at {layout.ContentBottom}px");
        Assert.True(layout.FirstRowTop > layout.ContentTop + 1,
            "free space sits above the first row");
    }

    [Fact]
    public async Task The_chat_pane_uses_the_library_drawer_background()
    {
        await using Journey session =
            await LibraryJourneyTests.OpenAsync(app);
        IPage page = session.Page;

        ILocator saved = (await LibraryHooks.RowAsync(page, LibraryHooks.SavedRow));
        string id = (await saved.GetAttributeAsync("data-recording-id"))!;
        await session.OpenRecordingAsync(saved);

        string chat = await page.Locator("[data-sk-chat]")
            .EvaluateAsync<string>("e => getComputedStyle(e).backgroundColor");
        Assert.Equal(await TokenColourAsync(page, "--drawer-background"), chat);
    }

    // Playwright deserializes evaluate results through a parameterless constructor.
    private sealed class LiveLayout
    {
        public double PaneHeight { get; set; }
        public double PlayerHeight { get; set; }
        public double PaneBottom { get; set; }
        public double PlayerBottom { get; set; }
        public double ViewBottom { get; set; }
        public bool Scrollable { get; set; }
        public double LastRowBottom { get; set; }
        public double LogBottom { get; set; }
    }

    private sealed class ShortLayout
    {
        public bool Overflowing { get; set; }
        public double FirstRowTop { get; set; }
        public double LastRowBottom { get; set; }
        public double ContentTop { get; set; }
        public double ContentBottom { get; set; }
    }

    private const string Transparent = "rgba(0, 0, 0, 0)";

    /// <summary>The log's computed scrollbar thumb colour, or its whole value when not a colour pair.</summary>
    private static Task<string> ThumbColourAsync(ILocator log) => log.EvaluateAsync<string>(
        """
        el => {
          const value = getComputedStyle(el).scrollbarColor;
          const match = value.match(/^rgba?\([^)]*\)/);
          return match ? match[0] : value;
        }
        """);

    private static Task<string> RingAsync(ILocator element) => element.EvaluateAsync<string>(
        "el => el.matches(':focus-visible') && getComputedStyle(el).outlineStyle === 'solid' && getComputedStyle(el).outlineWidth === '2px' ? getComputedStyle(el).outlineColor : 'no ring'");

    private static Task<string> TokenColourAsync(IPage page, string token) => page.EvaluateAsync<string>(
        """
        token => {
          const probe = document.createElement('span');
          probe.style.color = `var(${token})`;
          document.body.append(probe);
          const colour = getComputedStyle(probe).color;
          probe.remove();
          return colour;
        }
        """, token);

    private sealed class ChannelColours
    {
        public string Chat { get; set; } = "";
        public string Drawer { get; set; } = "";
        public string Shown { get; set; } = "";
    }
}
