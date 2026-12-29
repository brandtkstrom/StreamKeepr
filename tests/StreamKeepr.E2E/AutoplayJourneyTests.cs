using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace StreamKeepr.E2E;

/// <summary>
/// Up next, the end card and seen marks (#490). Viewing state is kept by the app, so every test
/// starts its own: a recording finished in one would change what is up next in another.
/// </summary>
[Trait("Category", "E2E")]
public sealed class AutoplayJourneyTests : IAsyncLifetime
{
    private const string Card = "[data-sk='end-card']";

    private readonly MockAppFixture _app = new("autoplay");

    public Task InitializeAsync() => _app.InitializeAsync();

    public Task DisposeAsync() => _app.DisposeAsync();

    [Fact]
    public async Task A_finished_recording_moves_on_to_the_next_unseen_one_and_back_returns()
    {
        await using Journey session = await OpenRecordingAsync("mock_nova/9100001");
        IPage page = session.Page;

        await FinishAsync(page);

        await Assertions.Expect(page.Locator($"{Card} [data-sk='end-heading']")).ToHaveTextAsync("Up next");
        await Assertions.Expect(page.Locator(Card)).ToContainTextAsync("Co-op horror night");
        await Assertions.Expect(page.Locator("[data-sk='end-count']")).ToContainTextAsync("Starts in");
        await new LibraryJourneyTests(_app).AssertAxeCleanAsync(page, "end-card-counting");

        await Assertions.Expect(page).ToHaveURLAsync(
            new Regex("/r/mock_nova/9100002$"), new() { Timeout = 20_000 });
        await PlayerHooks.WaitForPlayingAsync(page);
        await Assertions.Expect(page.Locator(Card)).ToBeHiddenAsync();

        await page.GoBackAsync();
        await Assertions.Expect(page).ToHaveURLAsync(new Regex("/r/mock_nova/9100001$"));
        await PlayerHooks.WaitForPausedAsync(page);
    }

    [Fact]
    public async Task Cancel_from_the_keyboard_stays_on_the_finished_recording()
    {
        await using Journey session = await OpenRecordingAsync("mock_nova/9100001");
        IPage page = session.Page;
        await FinishAsync(page);

        ILocator cancel = page.Locator("[data-sk='end-cancel']");
        await cancel.FocusAsync();
        await page.Keyboard.PressAsync("Enter");

        await Assertions.Expect(cancel).ToBeHiddenAsync();
        await Assertions.Expect(page.Locator("[data-sk='end-play']")).ToBeFocusedAsync();
        await StaysAsync(page, "/r/mock_nova/9100001");
        await Assertions.Expect(page.Locator("[data-sk='end-replay']")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task With_autoplay_off_the_card_offers_the_next_recording_without_a_countdown()
    {
        await using Journey session = await OpenRecordingAsync("mock_nova/9100001");
        IPage page = session.Page;
        ILocator autoplay = page.GetByRole(AriaRole.Switch, new() { Name = "Autoplay" });
        await Assertions.Expect(autoplay).ToHaveAttributeAsync("aria-checked", "true");
        await autoplay.ClickAsync();
        await Assertions.Expect(autoplay).ToHaveAttributeAsync("aria-checked", "false");

        await FinishAsync(page);

        await Assertions.Expect(page.Locator("[data-sk='end-count']")).ToBeHiddenAsync();
        await page.Locator("[data-sk='end-play']").ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(new Regex("/r/mock_nova/9100002$"));
        await Assertions.Expect(autoplay).ToHaveAttributeAsync("aria-checked", "false");
    }

    [Fact]
    public async Task A_caught_up_channel_shows_suggestions_that_do_not_start()
    {
        await using Journey session = await OpenRecordingAsync("mock_nova/9100002");
        IPage page = session.Page;

        await FinishAsync(page);

        await Assertions.Expect(page.Locator("[data-sk='end-suggestions'] a")).ToHaveCountAsync(3);
        await new LibraryJourneyTests(_app).AssertAxeCleanAsync(page, "end-card-suggestions");
        await Assertions.Expect(page.Locator("[data-sk='end-count']")).ToBeHiddenAsync();
    }

    [Fact]
    public async Task Marking_by_hand_changes_what_is_next_and_only_for_that_viewer()
    {
        await using Journey admin = await OpenRecordingAsync("mock_nova/9100002");
        ILocator mark = await TitleBlock.MenuItemAsync(admin.Page, "data-mark-seen");
        await Assertions.Expect(mark).ToContainTextAsync("Mark as seen");
        await mark.ClickAsync();
        await admin.GotoAsync(Url("mock_nova/9100001"));
        await FinishAsync(admin.Page);
        // The only newer recording on the channel is seen, so the card has suggestions instead.
        await Assertions.Expect(admin.Page.Locator("[data-sk='end-suggestions'] a")).ToHaveCountAsync(3);

        // Somebody signed out has seen neither recording.
        await using Journey visitor = await Journey.OpenAsync(_app);
        await visitor.Context.AddCookiesAsync(
            [new Cookie { Name = "sk-mock-signed-out", Value = "1", Url = _app.BaseUrl }]);
        await visitor.GotoAsync(Url("mock_nova/9100001"));
        await FinishAsync(visitor.Page);
        await Assertions.Expect(visitor.Page.Locator($"{Card} [data-sk='end-heading']")).ToHaveTextAsync("Up next");
        await Assertions.Expect(visitor.Page.Locator(Card)).ToContainTextAsync("Co-op horror night");
    }

    // A page that outlives its circuit is resumed on a new one, under whoever is signed in by then.
    [Fact]
    public async Task A_page_resumed_after_signing_out_elsewhere_still_saves_as_its_own_viewer()
    {
        await using Journey session = await OpenRecordingAsync("mock_nova/9100001");
        IPage page = session.Page;
        var signedOut = new Cookie { Name = "sk-mock-signed-out", Value = "1", Url = _app.BaseUrl };
        // In this order: a request in between would otherwise sign the Mock admin back in.
        await session.Context.AddCookiesAsync([signedOut]);
        await session.Context.ClearCookiesAsync(new() { Name = "sk-auth" });

        await page.EvaluateAsync("() => Blazor.pauseCircuit()");
        await page.Locator("[data-reconnect-resume]:visible").ClickAsync();
        await Assertions.Expect(page.Locator("#components-reconnect-modal")).ToBeHiddenAsync();
        await page.Locator("a[data-auth-state='disconnected']").WaitForAsync();
        await FinishAsync(page);

        // Signed out, the recording is still unseen: the page's viewer saw it, not the shared set.
        await using Journey visitor = await Journey.OpenAsync(_app);
        await visitor.Context.AddCookiesAsync([signedOut]);
        await visitor.GotoAsync(Url("mock_nova/9100001"));
        await Assertions.Expect(await TitleBlock.MenuItemAsync(visitor.Page, "data-mark-seen"))
            .ToHaveTextAsync("Mark as seen");

        await using Journey admin = await OpenRecordingAsync("mock_nova/9100001");
        await Assertions.Expect(await TitleBlock.MenuItemAsync(admin.Page, "data-mark-seen"))
            .ToHaveTextAsync("Mark as unseen");
    }

    private string Url(string recording) => $"{_app.BaseUrl}/r/{recording}";

    private async Task<Journey> OpenRecordingAsync(string recording)
    {
        Journey session = await Journey.OpenAsync(_app, Url(recording));
        await WaitForOpenRecordingAsync(session.Page);
        return session;
    }

    /// <summary>
    /// Waits for the enabled seek bar of the recording the address names (testing contract §6.1).
    /// A recording id ends with the stream id its address carries.
    /// </summary>
    private static Task WaitForOpenRecordingAsync(IPage page)
    {
        string streamId = new Uri(page.Url).Segments[^1];
        return page.Locator($"[data-sk-player][data-sk-recording$='_{streamId}'] [data-sk='seek'][aria-disabled='false']")
            .WaitForAsync(new() { Timeout = 30_000 });
    }

    /// <summary>Plays the last second of the open recording and waits for the end card.</summary>
    private static async Task FinishAsync(IPage page)
    {
        await WaitForOpenRecordingAsync(page);
        await page.Locator(PlayerHooks.VideoElement).EvaluateAsync(
            "async v => { v.muted = true; v.currentTime = v.duration - 1; await v.play(); }");
        await page.Locator(Card).WaitForAsync(new() { Timeout = 20_000 });
    }

    /// <summary>Waits past the countdown: nothing may have started.</summary>
    private static async Task StaysAsync(IPage page, string path)
    {
        await page.WaitForTimeoutAsync(11_000);
        Assert.EndsWith(path, new Uri(page.Url).AbsolutePath, StringComparison.Ordinal);
        await Assertions.Expect(page.Locator(Card)).ToBeVisibleAsync();
    }
}
