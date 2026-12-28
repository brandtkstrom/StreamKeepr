using Microsoft.Playwright;

namespace StreamKeepr.E2E;

/// <summary>
/// The chat-preferences popover (#380): a trigger in the desktop chat header, or above the phone
/// Chat tab's pane, opens the one ChatSettings component over the chat, and a change applies to
/// the open pane at once.
/// </summary>
[Collection(MockAppCollection.Name)]
[CaptureFailure]
[Trait("Category", "E2E")]
public sealed class ChatPreferencesJourneyTests(MockAppFixture app)
{
    private static readonly ViewportSize Desktop = new() { Width = 1280, Height = 820 };
    private static readonly ViewportSize Phone = new() { Width = 375, Height = 812 };
    private const string Ready = "[data-sk='seek'][aria-disabled='false']";

    [Fact]
    public async Task On_desktop_the_header_trigger_opens_the_panel_over_the_log_and_changes_apply_at_once()
    {
        await using Journey session = await LibraryJourneyTests.OpenAsync(app, viewport: Desktop);
        IPage page = session.Page;
        await OpenSavedRecordingAsync(session, page);
        await OpenChatAsync(page);

        ILocator trigger = page.Locator("[data-sk-chat] > header").GetByRole(
            AriaRole.Button, new() { Name = "Chat preferences", Exact = true });
        ILocator panel = page.Locator("[data-sk-chat] [data-chat-prefs-panel]");
        await Assertions.Expect(trigger).ToHaveAttributeAsync("aria-expanded", "false");
        await Assertions.Expect(panel).ToBeHiddenAsync();

        await trigger.ClickAsync();

        await Assertions.Expect(panel).ToBeVisibleAsync();
        await Assertions.Expect(trigger).ToHaveAttributeAsync("aria-expanded", "true");
        // Opening focuses the panel's first control; the panel is a labelled group, not a dialog.
        Assert.True(await panel.EvaluateAsync<bool>("el => el.contains(document.activeElement)"));
        // Anchored under the header, over the older messages, and clear of the pane's foot so
        // the newest messages stay visible below it.
        LocatorBoundingBoxResult header = (await page.Locator("[data-sk-chat] > header").BoundingBoxAsync())!;
        LocatorBoundingBoxResult panelBox = (await panel.BoundingBoxAsync())!;
        LocatorBoundingBoxResult pane = (await page.Locator("[data-sk-chat]").BoundingBoxAsync())!;
        Assert.True(panelBox.Y >= header.Y + header.Height - 1, "the panel sits under the header");
        Assert.True(panelBox.Y + panelBox.Height <= pane.Y + pane.Height - 60, "the newest messages stay visible");
        Assert.Contains("Applies to every recording", await panel.InnerTextAsync(), StringComparison.Ordinal);
        Assert.EndsWith("/settings#chat",
            await panel.GetByRole(AriaRole.Link).GetAttributeAsync("href") ?? "", StringComparison.Ordinal);

        // Player shortcuts are ignored while focus is in the panel.
        ILocator video = page.Locator("[data-sk='video']");
        bool paused = await video.EvaluateAsync<bool>("v => v.paused");
        await panel.GetByRole(AriaRole.Checkbox, new() { Name = "Show badges" }).FocusAsync();
        await page.Keyboard.PressAsync("k");
        Assert.Equal(paused, await video.EvaluateAsync<bool>("v => v.paused"));

        // A change applies to the open pane at once.
        ILocator pane1 = page.Locator("[data-sk-chat]");
        await Assertions.Expect(pane1).ToHaveAttributeAsync("data-badges", "true");
        await panel.GetByRole(AriaRole.Checkbox, new() { Name = "Show badges" }).UncheckAsync();
        await Assertions.Expect(pane1).ToHaveAttributeAsync("data-badges", "false");
        ILocator smoothScroll = panel.GetByRole(AriaRole.Checkbox, new() { Name = "Smooth scrolling" });
        await Assertions.Expect(smoothScroll).ToBeCheckedAsync();
        await smoothScroll.UncheckAsync();
        await Assertions.Expect(smoothScroll).Not.ToBeCheckedAsync();
        await panel.GetByRole(AriaRole.Combobox, new() { Name = "Chat font weight" }).SelectOptionAsync("700");
        await Assertions.Expect(pane1).ToHaveAttributeAsync("data-font-weight", "700");

        await new LibraryJourneyTests(app).AssertAxeCleanAsync(page, "chat-preferences-open");

        // Escape closes the panel, not the chat, and returns focus to the trigger.
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(panel).ToBeHiddenAsync();
        await Assertions.Expect(trigger).ToBeFocusedAsync();
        Assert.Equal("true", await pane1.GetAttributeAsync("data-open"));

        // The close control and an outside press close it too, each returning focus.
        await trigger.ClickAsync();
        await panel.GetByRole(AriaRole.Button, new() { Name = "Close chat preferences" }).ClickAsync();
        await Assertions.Expect(panel).ToBeHiddenAsync();
        await Assertions.Expect(trigger).ToBeFocusedAsync();
        await trigger.ClickAsync();
        await page.Locator("main").ClickAsync(new() { Position = new() { X = 4, Y = 4 } });
        await Assertions.Expect(panel).ToBeHiddenAsync();
        await Assertions.Expect(trigger).ToBeFocusedAsync();

        // The values persist: the Settings page shows the same choices after a reload.
        await session.ReloadAsync();
        await page.GotoAsync(new Uri(new Uri(page.Url), "/settings#chat").ToString());
        await Assertions.Expect(page.Locator("[data-chat-badges]")).Not.ToBeCheckedAsync();
        await Assertions.Expect(
            page.GetByRole(AriaRole.Checkbox, new() { Name = "Smooth scrolling" })).Not.ToBeCheckedAsync();
        await Assertions.Expect(page.Locator("[data-chat-font-weight]")).ToHaveValueAsync("700");
    }

    [Fact]
    public async Task On_a_phone_the_chat_tab_control_opens_the_panel_with_chat_still_visible()
    {
        await using Journey session = await LibraryJourneyTests.OpenAsync(app, viewport: Phone, hasTouch: true);
        IPage page = session.Page;
        await OpenSavedRecordingAsync(session, page);

        // The control sits in the tab bar's free end, beside the Chat, Info, and Stats tabs.
        ILocator tabs = page.Locator("[data-watch-tabs]");
        ILocator trigger = tabs.Locator("[data-chat-prefs][data-placement='tab']")
            .GetByRole(AriaRole.Button, new() { Name = "Chat preferences", Exact = true });
        ILocator panel = tabs.Locator("[data-chat-prefs][data-placement='tab'] [data-chat-prefs-panel]");
        await trigger.WaitForAsync();
        Assert.Equal(0, await page.Locator("[role='tabpanel'] [data-chat-prefs]").CountAsync());

        await trigger.ClickAsync();

        await Assertions.Expect(panel).ToBeVisibleAsync();
        LocatorBoundingBoxResult panelBox = (await panel.BoundingBoxAsync())!;
        LocatorBoundingBoxResult bar = (await page.GetByRole(AriaRole.Tab, new() { Name = "Chat" }).BoundingBoxAsync())!;
        LocatorBoundingBoxResult log = (await page.Locator("[role='tabpanel'] [data-sk='chat-log']").BoundingBoxAsync())!;
        Assert.True(panelBox.Width <= Phone.Width + 1, "the panel fits the phone");
        Assert.True(panelBox.Y >= bar.Y + bar.Height - 1, "the panel drops from under the tab bar");
        Assert.True(panelBox.Y + panelBox.Height < log.Y + log.Height - 40, "chat stays visible below the panel");

        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(panel).ToBeHiddenAsync();
        await Assertions.Expect(trigger).ToBeFocusedAsync();
    }

    private static async Task OpenSavedRecordingAsync(Journey session, IPage page)
    {
        ILocator saved = await LibraryHooks.RowAsync(page, LibraryHooks.SavedRow);
        await session.OpenRecordingAsync(saved);
        await page.Locator(Ready).WaitForAsync(new() { Timeout = 30_000 });
    }

    private static async Task OpenChatAsync(IPage page)
    {
        if (await page.Locator("[data-sk-chat]").GetAttributeAsync("data-open") == "true")
            return;

        await page.Locator("[data-sk-player] [data-sk='chat']").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-sk-chat]').dataset.open === 'true'");
    }
}
