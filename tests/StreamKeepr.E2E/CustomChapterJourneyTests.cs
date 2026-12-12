using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static StreamKeepr.E2E.LibraryJourneyTests;
using static StreamKeepr.E2E.PlayerHooks;

namespace StreamKeepr.E2E;

/// <summary>
/// Custom chapters across the player and the chapter list together (#464): adding one from the
/// player, its styling beside automatic chapters, inline rename and delete, and what a signed-out
/// viewer sees in open mode. Every change must reach both views without reloading playback.
/// </summary>
[CaptureFailure]
[Trait("Category", "E2E")]
public sealed class CustomChapterJourneyTests : IAsyncLifetime
{
    // Custom chapters are stored, and other journeys count chapters and ticks, so this class owns
    // a disposable app like the delete and keep journeys.
    private readonly MockAppFixture _app = new("custom-chapters");

    // A finished recording with no chapters, so its Chapters panel starts absent. Not "Chill art
    // stream": the Mock feed reopens that channel live partway through a run.
    private const string NoChapters = "Late night jazz";

    // A finished recording with one automatic chapter at 0:04.
    private const string WithAutomatic = "Retro marathon";

    private const string Panel = "[data-chapters-panel]";
    private const string List = Panel + " [data-chapter-list]";
    private const string CustomRow = List + " [data-custom-chapter]";
    private const string CustomTick = "[data-sk='ticks'] > [data-chapter-custom]";
    private const string AutomaticTick = "[data-sk='ticks'] > :not([data-chapter-custom])";

    // One seek-bar arrow step (docs/player-contract.md, player shortcuts).
    private const int SeekStepSeconds = 5;
    private const string Popover = "[data-sk='chapter-popover']";
    private const string PopoverInput = "[data-sk='chapter-popover-input']";

    public Task InitializeAsync() => _app.InitializeAsync();

    public Task DisposeAsync() => _app.DisposeAsync();

    [Fact]
    public async Task An_admin_adds_chapters_from_the_player_by_button_and_B_without_reloading_playback()
    {
        await using Journey session = await OpenAsync(_app);
        IPage page = session.Page;
        await OpenPlayingAsync(session, NoChapters);

        Assert.Equal(0, await page.Locator(Panel).CountAsync());
        Assert.Equal(0, await page.Locator(CustomTick).CountAsync());

        // Off 0:00 while playing: a chapter inside the first second gets no tick by design.
        await SeekForwardAsync(page, steps: 1);
        ILocator add = page.Locator("[data-sk='add-chapter']");
        await Assertions.Expect(add).ToBeVisibleAsync();
        PlaybackWatch playback = await PlaybackWatch.StartAsync(page);

        // The button pauses a playing video and offers the floored playhead's default title,
        // selected so typing replaces it. Esc cancels and playback resumes.
        await add.ClickAsync();
        await AssertPopoverOpenAsync(page);
        await WaitForPausedAsync(page);
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(page.Locator(Popover)).ToBeHiddenAsync();
        await WaitForPlayingAsync(page);
        Assert.Equal(0, await page.Locator(Panel).CountAsync());
        Assert.Equal(0, await page.Locator(CustomTick).CountAsync());

        // B pauses a playing video the same way; Enter saves the default title and resumes.
        // The Chapters panel appears on 0 → 1 and the seek bar gains a tick at that second.
        await page.Locator("[data-sk='seek']").FocusAsync();
        await page.Keyboard.PressAsync("b");
        (string first, int firstSecond) = await AssertPopoverOpenAsync(page);
        await WaitForPausedAsync(page);
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(page.Locator(Popover)).ToBeHiddenAsync();
        await WaitForPlayingAsync(page);
        await Assertions.Expect(page.Locator(Panel)).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator(CustomTick)).ToHaveCountAsync(1);
        await AssertTickAtAsync(page, page.Locator(CustomTick), firstSecond);
        await OpenChaptersPanelAsync(page);
        await Assertions.Expect(page.Locator(CustomRow)).ToHaveCountAsync(1);
        await Assertions.Expect(page.Locator(CustomRow)).ToContainTextAsync(first);

        // The button opened while paused: it stays paused after saving a typed title.
        await page.Locator("[data-sk='play']").ClickAsync();
        await WaitForPausedAsync(page);
        await SeekForwardAsync(page, steps: 2);
        await add.ClickAsync();
        await AssertPopoverOpenAsync(page);
        await page.Locator(PopoverInput).FillAsync("Encore");
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(page.Locator(Popover)).ToBeHiddenAsync();
        // Saving resumes synchronously when it should, so one read proves it stayed paused.
        Assert.True(await Video(page, "v => v.paused"));
        await Assertions.Expect(page.Locator(CustomTick)).ToHaveCountAsync(2);
        await Assertions.Expect(page.Locator(CustomRow).Filter(new() { HasText = "Encore" })).ToHaveCountAsync(1);

        await playback.AssertNotReloadedAsync();
    }

    [Fact]
    public async Task The_add_chapter_popover_works_in_fullscreen()
    {
        await using Journey session = await OpenAsync(_app);
        IPage page = session.Page;
        await OpenPlayingAsync(session, NoChapters);
        await SeekForwardAsync(page, steps: 1);

        await page.Locator("[data-sk='fullscreen']").ClickAsync();
        await page.WaitForFunctionAsync("document.fullscreenElement !== null");

        await page.Keyboard.PressAsync("b");
        await AssertPopoverOpenAsync(page);
        Assert.True(await page.Locator(Popover).EvaluateAsync<bool>(
            "p => document.fullscreenElement.contains(p)"), "the popover renders inside the fullscreen element");
        Assert.True(await page.Locator(Popover).EvaluateAsync<bool>(
            """
            p => {
                const box = p.getBoundingClientRect();
                return box.left >= 0 && box.top >= 0
                    && box.right <= window.innerWidth && box.bottom <= window.innerHeight;
            }
            """), "the popover fits the fullscreen window");

        await page.Locator(PopoverInput).FillAsync("Fullscreen chapter");
        await page.Locator("[data-sk='chapter-popover-save']").ClickAsync();
        await Assertions.Expect(page.Locator(Popover)).ToBeHiddenAsync();
        await Assertions.Expect(page.Locator(CustomTick)).ToHaveCountAsync(1);
        Assert.True(await page.EvaluateAsync<bool>("() => document.fullscreenElement !== null"),
            "saving keeps fullscreen");

        await page.Keyboard.PressAsync("f");
        await page.WaitForFunctionAsync("document.fullscreenElement === null");
        await OpenChaptersPanelAsync(page);
        await Assertions.Expect(page.Locator(CustomRow).Filter(new() { HasText = "Fullscreen chapter" })).ToHaveCountAsync(1);
    }

    [Fact]
    public async Task Custom_chapters_stand_apart_seek_and_rename_or_delete_inline_in_both_views()
    {
        await using Journey session = await OpenAsync(_app);
        IPage page = session.Page;
        await OpenPlayingAsync(session, WithAutomatic);
        await page.Locator("[data-sk='play']").ClickAsync();
        await WaitForPausedAsync(page);
        await SeekForwardAsync(page, steps: 2);
        int second = await AddChapterWithKeyAsync(page, "Boss fight");
        PlaybackWatch playback = await PlaybackWatch.StartAsync(page);
        await OpenChaptersPanelAsync(page);

        // Distinct styling beside read-only automatic chapters, on the list and the seek bar.
        ILocator custom = page.Locator(List + " [data-chapter-custom]");
        ILocator automatic = page.Locator(List + " [data-chapter]:not([data-chapter-custom])");
        await Assertions.Expect(custom).ToHaveCountAsync(1);
        Assert.True(await automatic.CountAsync() > 0, "the recording keeps its automatic chapters");
        await Assertions.Expect(custom.Locator("[data-chapter-custom-label]")).ToHaveTextAsync("Custom");
        // Only the custom chapter offers edit controls.
        Assert.Equal(1, await page.Locator(List + " [data-chapter-edit]").CountAsync());
        Assert.Equal(1, await page.Locator(List + " [data-chapter-delete]").CountAsync());
        Assert.Equal(1, await page.Locator(CustomRow + " [data-chapter-edit]").CountAsync());
        Assert.Equal(1, await page.Locator(CustomRow + " [data-chapter-delete]").CountAsync());
        await page.Mouse.MoveAsync(0, 0); // hover restyles a chapter's time
        await Assertions.Expect(custom.Locator("[data-chapter-time]")).Not.ToHaveCSSAsync(
            "color", await Style(automatic.First.Locator("[data-chapter-time]"), "color"));
        await Assertions.Expect(page.Locator(CustomTick)).Not.ToHaveCSSAsync(
            "background-color", await Style(page.Locator(AutomaticTick).First, "background-color"));
        await AssertTickAtAsync(page, page.Locator(CustomTick), second);

        // Clicking it seeks the player to its second (from an automatic chapter first, so it moves).
        await automatic.Last.ClickAsync();
        await custom.ClickAsync();
        await WaitForTimeAsync(page, second, tolerance: 0.5);
        await Assertions.Expect(page.Locator("[data-sk='chapter-title']")).ToHaveTextAsync("Boss fight");

        // Rename inline: the list and the player's chapter strip follow.
        await page.Locator(List + " [data-chapter-edit]").ClickAsync();
        ILocator rename = page.Locator(List + " [data-chapter-rename] input");
        await rename.FillAsync("Final boss");
        await rename.PressAsync("Enter");
        await Assertions.Expect(custom).ToContainTextAsync("Final boss");
        await Assertions.Expect(page.Locator("[data-sk='chapter-title']")).ToHaveTextAsync("Final boss");

        // Delete inline after confirming: the row and its tick go; automatic chapters keep the panel.
        await page.Locator(List + " [data-chapter-delete]").ClickAsync();
        await page.Locator(List + " [data-chapter-delete-confirm-button]").ClickAsync();
        await Assertions.Expect(custom).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator(CustomTick)).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator(Panel)).ToBeVisibleAsync();
        await playback.AssertNotReloadedAsync();
    }

    [Fact]
    public async Task Deleting_the_only_chapter_hides_the_Chapters_panel_without_reloading_playback()
    {
        await using Journey session = await OpenAsync(_app);
        IPage page = session.Page;
        await OpenPlayingAsync(session, NoChapters);
        await page.Locator("[data-sk='play']").ClickAsync();
        await WaitForPausedAsync(page);
        await SeekForwardAsync(page, steps: 1);
        await AddChapterWithKeyAsync(page, "Only one");
        PlaybackWatch playback = await PlaybackWatch.StartAsync(page);
        await OpenChaptersPanelAsync(page);
        await page.Locator(List + " [data-chapter-delete]").ClickAsync();
        await page.Locator(List + " [data-chapter-delete-confirm-button]").ClickAsync();
        await Assertions.Expect(page.Locator(Panel)).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator(CustomTick)).ToHaveCountAsync(0);
        await playback.AssertNotReloadedAsync();
    }

    [Fact]
    public async Task Signed_out_in_open_mode_custom_chapters_stay_visible_and_seekable_but_not_editable()
    {
        await using Journey session = await OpenAsync(_app);
        IPage page = session.Page;
        await OpenPlayingAsync(session, WithAutomatic);
        await page.Locator("[data-sk='play']").ClickAsync();
        await WaitForPausedAsync(page);
        await SeekForwardAsync(page, steps: 2);
        int second = await AddChapterWithKeyAsync(page, "Viewer highlight");
        string recordingUrl = page.Url;
        // The address names the broadcast, so the record id comes from the player rather than the URL.
        string recordingId = await page.Locator("[data-sk-player]").First.GetAttributeAsync("data-sk-recording")
            ?? throw new InvalidOperationException("The player names no recording.");

        await page.GetByRole(AriaRole.Button, new() { Name = "Twitch account: Mock Admin" }).ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = "Disconnect" }).ClickAsync();
        await page.Locator("a[data-auth-state='disconnected']").WaitForAsync(new() { Timeout = 15_000 });
        await session.GotoAsync(recordingUrl, JourneyReady.Shell);
        await session.WaitForRecordingAsync(recordingId);

        await Assertions.Expect(page.Locator("[data-sk='add-chapter']")).ToBeHiddenAsync();

        // B is not a player key for a signed-out viewer: playback carries on with no popover.
        await page.Locator("[data-sk='play']").ClickAsync();
        await WaitForPlayingAsync(page);
        await page.Locator("[data-sk='seek']").FocusAsync();
        await page.Keyboard.PressAsync("b");
        double pressedAt = await page.Locator(VideoElement).EvaluateAsync<double>("v => v.currentTime");
        await page.WaitForFunctionAsync(
            "t => document.querySelector('[data-sk=video]').currentTime >= t", pressedAt + 1);
        Assert.False(await Video(page, "v => v.paused"));
        await Assertions.Expect(page.Locator(Popover)).ToBeHiddenAsync();

        await OpenChaptersPanelAsync(page);
        ILocator custom = page.Locator(List + " [data-chapter-custom]");
        await Assertions.Expect(custom).ToContainTextAsync("Viewer highlight");
        await Assertions.Expect(page.Locator(CustomTick)).ToHaveCountAsync(1);
        Assert.Equal(0, await page.Locator(List + " [data-chapter-edit]").CountAsync());
        Assert.Equal(0, await page.Locator(List + " [data-chapter-delete]").CountAsync());

        await custom.ClickAsync();
        await WaitForTimeAsync(page, second, tolerance: 0.5);
    }

    /// <summary>Opens a recording from the library; selecting a row starts it playing.</summary>
    private static async Task OpenPlayingAsync(Journey session, string title)
    {
        ILocator row = await LibraryHooks.RowAsync(session.Page, LibraryHooks.Row, title);
        await session.OpenRecordingAsync(row);
        await WaitForPlayingAsync(session.Page);
    }

    /// <summary>
    /// Asserts the popover is open with focus in its input and the default title
    /// <c>Chapter at {timecode}</c> fully selected, and returns that title and its second.
    /// </summary>
    private static async Task<(string Title, int Second)> AssertPopoverOpenAsync(IPage page)
    {
        await Assertions.Expect(page.Locator(Popover)).ToBeVisibleAsync();
        ILocator input = page.Locator(PopoverInput);
        await Assertions.Expect(input).ToBeFocusedAsync();
        // Opening pauses, so the playhead now holds the draft's second. The player floors its
        // last reported time, which can trail the element's by a tick when it opened mid-play.
        int playhead = await PlayheadSecondAsync(page);
        string time = await page.Locator("[data-sk='chapter-popover-time']").InnerTextAsync();
        Match parts = Regex.Match(time, @"^(\d+):(\d{2})$");
        Assert.True(parts.Success, $"the popover shows a timecode: {time}");
        int second = (int.Parse(parts.Groups[1].Value) * 60) + int.Parse(parts.Groups[2].Value);
        Assert.InRange(second, playhead - 1, playhead);
        string title = $"Chapter at {time}";
        await Assertions.Expect(input).ToHaveValueAsync(title);
        Assert.True(await input.EvaluateAsync<bool>(
            "i => i.selectionStart === 0 && i.selectionEnd === i.value.length"), "the default title is selected");
        return (title, second);
    }

    /// <summary>Adds a chapter at the paused playhead with B and returns its whole second.</summary>
    private static async Task<int> AddChapterWithKeyAsync(IPage page, string title)
    {
        int before = await page.Locator(CustomTick).CountAsync();
        await page.Locator("[data-sk='seek']").FocusAsync();
        await page.Keyboard.PressAsync("b");
        (_, int second) = await AssertPopoverOpenAsync(page);
        await page.Locator(PopoverInput).FillAsync(title);
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(page.Locator(Popover)).ToBeHiddenAsync();
        await Assertions.Expect(page.Locator(CustomTick)).ToHaveCountAsync(before + 1);
        return second;
    }

    /// <summary>Moves the playhead forward by whole seek-bar steps.</summary>
    private static async Task SeekForwardAsync(IPage page, int steps)
    {
        double start = await page.Locator(VideoElement).EvaluateAsync<double>("v => v.currentTime");
        await page.Locator("[data-sk='seek']").FocusAsync();
        for (int i = 0; i < steps; i++)
            await page.Keyboard.PressAsync("ArrowRight");
        await page.WaitForFunctionAsync(
            "t => document.querySelector('[data-sk=video]').currentTime >= t",
            start + (SeekStepSeconds * steps) - 0.5);
    }

    /// <summary>Expands the Chapters panel when its saved state is collapsed.</summary>
    private static async Task OpenChaptersPanelAsync(IPage page)
    {
        ILocator panel = page.Locator(Panel);
        await panel.WaitForAsync();
        if (await panel.GetAttributeAsync("data-expanded") != "true")
            await panel.Locator("[data-collapsible-toggle]").ClickAsync();
        await Assertions.Expect(panel).ToHaveAttributeAsync("data-expanded", "true");
        await page.Locator(List).WaitForAsync();
    }

    private static async Task<int> PlayheadSecondAsync(IPage page) =>
        (int)Math.Floor(await page.Locator(VideoElement).EvaluateAsync<double>("v => v.currentTime"));

    /// <summary>Asserts a seek-bar tick sits at the given second of the bar's range, within a quarter second.</summary>
    private static async Task AssertTickAtAsync(IPage page, ILocator tick, int second)
    {
        double max = double.Parse(
            (await page.Locator("[data-sk='seek']").GetAttributeAsync("aria-valuemax"))!,
            System.Globalization.CultureInfo.InvariantCulture);
        double left = await tick.EvaluateAsync<double>("t => parseFloat(t.style.left)");
        Assert.InRange(left * max / 100, second - 0.25, second + 0.25);
    }

    private static Task<string> Style(ILocator locator, string property) =>
        locator.EvaluateAsync<string>("(e, p) => getComputedStyle(e).getPropertyValue(p)", property);

    /// <summary>
    /// Proves a chapter change reached the player without reloading playback: the same video
    /// element keeps its source, and no playlist is fetched again.
    /// </summary>
    private sealed class PlaybackWatch
    {
        private readonly IPage _page;
        private int _playlistRequests;

        private PlaybackWatch(IPage page)
        {
            _page = page;
            page.Request += (_, request) =>
            {
                if (request.Url.Contains(".m3u8", StringComparison.Ordinal))
                    Interlocked.Increment(ref _playlistRequests);
            };
        }

        public static async Task<PlaybackWatch> StartAsync(IPage page)
        {
            await page.Locator(VideoElement).EvaluateAsync(
                "v => { v.dataset.e2eMark = 'kept'; window.__skE2eSrc = v.currentSrc; }");
            return new PlaybackWatch(page);
        }

        public async Task AssertNotReloadedAsync()
        {
            Assert.True(await _page.Locator(VideoElement).EvaluateAsync<bool>(
                "v => v.dataset.e2eMark === 'kept' && v.currentSrc === window.__skE2eSrc"),
                "the player kept its video element and source");
            Assert.Equal(0, Volatile.Read(ref _playlistRequests));
        }
    }
}
