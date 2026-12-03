using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static StreamKeepr.E2E.LibraryJourneyTests;

namespace StreamKeepr.E2E;

[Collection(MockAppCollection.Name)]
[CaptureFailure]
[Trait("Category", "E2E")]
public sealed class SettingsJourneyTests(MockAppFixture app)
{
    [Fact]
    public async Task An_admin_adds_and_removes_a_channel_and_errors_show_inline()
    {
        await using Journey session = await OpenAsync(app, "/settings");
        IPage page = session.Page;

        ILocator rows = page.Locator("[data-channel]");
        await rows.First.WaitForAsync();
        Assert.True(await rows.CountAsync() >= 4, "the seeded channels are listed");
        Assert.Equal(0, await page.Locator("[data-channel='mock_wren']").CountAsync());
        Assert.Equal(
            await rows.CountAsync(),
            await page.Locator("[data-push='connected']").CountAsync());
        Assert.Equal("realtime", (await page.Locator("[data-push='connected']").First.InnerTextAsync()).Trim().ToLowerInvariant());
        await new LibraryJourneyTests(app).AssertAxeCleanAsync(page, "settings");

        // Account holds the sign-in state and the connection summary; Details starts collapsed.
        await page.Locator("[data-settings-tab=account]").ClickAsync();
        Assert.Equal("Signed in", (await page.Locator("[data-account-connected]").InnerTextAsync()).Trim());
        Assert.Equal(
            "Connected",
            await page.Locator("[data-connection]").GetAttributeAsync("data-connection"));
        Assert.Equal("full", await page.Locator("[data-coverage]").GetAttributeAsync("data-coverage"));
        Assert.False(await page.Locator("[data-transport]").IsVisibleAsync());
        await page.Locator("[data-connection-details] summary").ClickAsync();
        Assert.Equal("Mock", await page.Locator("[data-transport]").InnerTextAsync());
        await new LibraryJourneyTests(app).AssertAxeCleanAsync(page, "settings-account");
        await page.Locator("[data-settings-tab=chat]").ClickAsync();
        await new LibraryJourneyTests(app).AssertAxeCleanAsync(page, "settings-chat");
        await page.Locator("[data-settings-tab=channels]").ClickAsync();

        ILocator input = page.Locator("[data-channel-login]");
        ILocator add = page.Locator("[data-channel-add]");

        // An unknown login is an inline alert and the input keeps its value.
        await input.FillAsync("mock_nobody");
        await add.ClickAsync();
        ILocator error = page.Locator("[data-channel-add-error]");
        await error.WaitForAsync();
        Assert.Contains("No Twitch channel is named", await error.InnerTextAsync());
        Assert.Equal("mock_nobody", await input.InputValueAsync());

        // A duplicate is refused too.
        await input.FillAsync("mock_nova");
        await input.PressAsync("Enter");
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-channel-add-error]')?.textContent.includes('already watched')");

        // Trimmed and lowercased; success clears the input and keeps focus there.
        await input.FillAsync("  Mock_Wren ");
        await add.ClickAsync();
        ILocator wren = page.Locator("[data-channel='mock_wren']");
        await wren.WaitForAsync();
        Assert.Contains("Wren Field", await wren.InnerTextAsync());
        Assert.Equal("", await input.InputValueAsync());
        Assert.True(await input.EvaluateAsync<bool>("i => i === document.activeElement"));
        await Feedback.Snackbar(page, "Channel added").WaitForAsync();

        await wren.Locator("[data-channel-remove]").ClickAsync();
        ILocator dialog = Feedback.Dialog(page, new Regex("^Remove "));
        await dialog.WaitForAsync();
        // A freshly added channel has no recordings: nothing to keep and nothing to delete.
        Assert.DoesNotContain("Recordings are kept", await dialog.InnerTextAsync());
        Assert.Equal(0, await page.Locator("[data-channel-remove-delete]").CountAsync());
        await page.Locator("[data-channel-remove-confirm]").ClickAsync();

        await wren.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 45_000 });
        await Feedback.Snackbar(page, "Channel removed").WaitForAsync();
    }

    [Fact]
    public async Task Removing_a_channel_with_recordings_offers_to_delete_them_and_cancel_changes_nothing()
    {
        await using Journey session = await OpenAsync(app, "/settings");
        IPage page = session.Page;
        ILocator row = page.Locator("[data-channel]").First;
        await row.WaitForAsync();
        string channel = (await row.GetAttributeAsync("data-channel"))!;

        // Pick a seeded channel that owns recordings; the shared mock library must stay intact,
        // so this journey only inspects the dialog and cancels.
        ILocator rows = page.Locator("[data-channel]");
        int count = await rows.CountAsync();
        ILocator? withRecordings = null;
        for (int i = 0; i < count && withRecordings is null; i++)
        {
            ILocator candidate = rows.Nth(i);
            await candidate.Locator("[data-channel-remove]").ClickAsync();
            ILocator open = Feedback.Dialog(page, new Regex("^Remove "));
            await open.WaitForAsync();
            if (await page.Locator("[data-channel-remove-delete]").CountAsync() > 0)
                withRecordings = candidate;
            else
                await page.Locator("[data-channel-remove-cancel]").ClickAsync();
        }

        Assert.NotNull(withRecordings);
        ILocator dialog = Feedback.Dialog(page, new Regex("^Remove "));
        ILocator box = page.Locator("input[data-channel-remove-delete]");
        Assert.Contains("Also permanently delete", await dialog.InnerTextAsync());
        Assert.Contains("Recordings are kept", await dialog.InnerTextAsync());
        Assert.False(await box.IsCheckedAsync());
        Assert.Equal("Remove", (await page.Locator("[data-channel-remove-confirm]").InnerTextAsync()).Trim());

        await box.CheckAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-channel-remove-body]')?.textContent.includes('permanently deleted')");
        Assert.Contains("permanently deleted", await page.Locator("[data-channel-remove-body]").InnerTextAsync());
        Assert.Equal(
            "Remove and delete",
            (await page.Locator("[data-channel-remove-confirm]").InnerTextAsync()).Trim());

        await page.Locator("[data-channel-remove-cancel]").ClickAsync();
        Assert.Equal(count, await rows.CountAsync());
        Assert.NotEmpty(channel);
    }

    [Fact]
    public async Task Signed_out_settings_shows_the_connect_prompt_without_channel_data()
    {
        await using Journey session = await OpenAsync(app);
        IPage page = session.Page;

        // Sign out through the top bar, then open Settings.
        await page.GetByRole(AriaRole.Button, new() { Name = "Twitch account: Mock Admin" }).ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = "Disconnect" }).ClickAsync();
        await page.Locator("a[data-auth-state='disconnected']").WaitForAsync(new() { Timeout = 15_000 });
        await session.GotoAsync($"{app.BaseUrl}/settings", JourneyReady.Shell);

        ILocator prompt = page.Locator("[data-settings-signed-out]");
        await prompt.WaitForAsync();
        Assert.Contains("Connect Twitch to manage channels", await prompt.InnerTextAsync());
        Assert.Equal(0, await page.Locator("[data-channel]").CountAsync());
        Assert.Equal(
            "/api/auth/twitch/login?returnUrl=%2Fsettings",
            await prompt.Locator("a[data-twitch-connect]").GetAttributeAsync("href"));
        await new LibraryJourneyTests(app).AssertAxeCleanAsync(page, "settings-signed-out");
    }

    [Fact]
    public async Task An_admin_pauses_and_resumes_a_channel_and_the_library_shows_paused()
    {
        await using Journey session = await OpenAsync(app, "/settings");
        IPage page = session.Page;

        ILocator row = page.Locator("[data-channel='mock_nova']");
        await row.WaitForAsync();
        await row.Locator("[data-channel-stop]").ClickAsync();

        ILocator dialog = Feedback.Dialog(page, new Regex("^(Stop recording for|Pause) "));
        await dialog.WaitForAsync();
        Assert.Contains("stays paused", await dialog.InnerTextAsync());
        await page.Locator("[data-channel-stop-confirm]").ClickAsync();

        await row.Locator("[data-channel-resume]").WaitForAsync();
        Assert.Contains("PAUSED", await row.Locator("[data-channel-state]").InnerTextAsync());
        await Feedback.Snackbar(page, "Channel paused").WaitForAsync();
        await new LibraryJourneyTests(app).AssertAxeCleanAsync(page, "settings-paused");

        await session.GotoAsync(app.BaseUrl);
        await LibraryHooks.OpenLibraryAsync(page);
        await page.Locator(LibraryHooks.Channel).First.WaitForAsync();
        Assert.Contains(
            "Paused",
            await page.Locator(LibraryHooks.ChannelFor("mock_nova") + " [data-channel-meta]").TextContentAsync());
        Assert.Equal(
            0,
            await page.Locator(LibraryHooks.ChannelFor("mock_nova") + " [data-live-ring]").CountAsync());

        await session.GotoAsync($"{app.BaseUrl}/settings", JourneyReady.Shell);
        row = page.Locator("[data-channel='mock_nova']");
        await row.Locator("[data-channel-resume]").WaitForAsync();
        await row.Locator("[data-channel-resume]").ClickAsync();
        await row.Locator("[data-channel-stop]").WaitForAsync();
        await Feedback.Snackbar(page, "Recording resumed").WaitForAsync();
        Assert.Contains("WATCHING", await row.Locator("[data-channel-state]").InnerTextAsync());
        await new LibraryJourneyTests(app).AssertAxeCleanAsync(page, "settings-resumed");
    }

    [Fact]
    public async Task Exit_settings_returns_to_the_previous_page_or_home()
    {
        await using Journey session = await OpenAsync(app);
        IPage page = session.Page;

        // From a recording, the exit goes back to it through browser history.
        ILocator row = await LibraryHooks.RowAsync(page);
        string id = (await row.GetAttributeAsync("data-recording-id"))!;
        await session.OpenRecordingAsync(row);
        // The account menu's Settings link navigates to the page, leaving the recording.
        await page.GetByRole(AriaRole.Button, new() { Name = "Twitch account: Mock Admin" }).ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = "Manage Twitch connection" }).ClickAsync();
        await Journey.WaitForUrlAsync(page, url => new Uri(url).AbsolutePath == "/settings");
        // "Manage Twitch connection" deep links to the Account tab.
        await page.Locator("[data-account-name]").WaitForAsync();
        await page.Locator("[data-settings-exit][data-sk-ready]").WaitForAsync(
            new() { State = WaitForSelectorState.Attached });
        await page.GetByRole(AriaRole.Button, new() { Name = "Exit settings" }).ClickAsync();
        await Journey.WaitForUrlAsync(page, url => new Uri(url).AbsolutePath == $"/r/{id}");

        // Opened directly, there is no StreamKeepr page to go back to: Esc goes Home.
        await session.GotoAsync($"{app.BaseUrl}/settings", JourneyReady.Shell);
        await page.Locator("[data-channel]").First.WaitForAsync();
        await page.Locator("[data-settings-exit][data-sk-ready]").WaitForAsync(new() { State = WaitForSelectorState.Attached });
        await page.Keyboard.PressAsync("Escape");
        await Journey.WaitForUrlAsync(page, url => new Uri(url).AbsolutePath == "/");
    }

    [Fact]
    public async Task An_admin_turns_retention_on_in_Recordings_and_Details_shows_the_expiry()
    {
        await using Journey session = await OpenAsync(app);
        IPage page = session.Page;
        await session.GotoAsync($"{app.BaseUrl}/settings#recordings", JourneyReady.Shell);

        await Assertions.Expect(page.Locator("[role=tab][aria-selected=true]"))
            .ToHaveAttributeAsync("data-settings-tab", "recordings");
        ILocator toggle = page.Locator("[data-retention-toggle]");
        await toggle.WaitForAsync();
        await new LibraryJourneyTests(app).AssertAxeCleanAsync(page, "settings-recordings");

        try
        {
            await toggle.CheckAsync();
            Assert.Equal("5", await page.Locator("[data-retention-days]").InputValueAsync());
            // 365 days expires nothing, so saving needs no confirmation.
            await page.Locator("[data-retention-days]").FillAsync("365");
            await page.Locator("[data-retention-save]").ClickAsync();
            await Assertions.Expect(page.Locator("[data-retention-help]"))
                .ToContainTextAsync("deleted 365 days after they end");
            await new LibraryJourneyTests(app).AssertAxeCleanAsync(page, "settings-recordings-on");

            await session.GotoAsync(app.BaseUrl, JourneyReady.Shell);
            await session.OpenRecordingAsync(await LibraryHooks.RowAsync(page, LibraryHooks.SavedRow));
            await page.Locator("[data-details-expires]").WaitForAsync();
            await new LibraryJourneyTests(app).AssertAxeCleanAsync(page, "details-expiry");
        }
        catch
        {
            // Report the failure itself: cleanup would fail on a page that is already gone.
            await ResetRetentionAsync(session, page).ContinueWith(_ => { }, TaskScheduler.Default);
            throw;
        }

        await ResetRetentionAsync(session, page);
    }

    // The mock app is shared: leave retention Off for the other journeys.
    private async Task ResetRetentionAsync(Journey session, IPage page)
    {
        await session.GotoAsync($"{app.BaseUrl}/settings#recordings", JourneyReady.Shell);
        ILocator on = page.Locator("[data-retention-toggle]");
        await on.WaitForAsync();
        if (await on.IsCheckedAsync())
        {
            await on.UncheckAsync();
            await page.Locator("[data-retention-save]").ClickAsync();
            await Assertions.Expect(page.Locator("[data-retention-help]")).ToContainTextAsync("Off.");
        }
    }

    [Theory]
    [InlineData("", "channels")]
    [InlineData("#chat", "chat")]
    [InlineData("#recordings", "recordings")]
    [InlineData("#account", "account")]
    [InlineData("#twitch", "account")]
    public async Task The_fragment_selects_the_tab_and_switching_adds_no_history_entry(string fragment, string selected)
    {
        await using Journey session = await OpenAsync(app);
        IPage page = session.Page;
        await session.GotoAsync($"{app.BaseUrl}/settings{fragment}", JourneyReady.Shell);

        await Assertions.Expect(page.Locator("[role=tab][aria-selected=true]")).ToHaveAttributeAsync("data-settings-tab", selected);
        int length = await page.EvaluateAsync<int>("() => history.length");

        await page.Locator("[data-settings-tab=chat]").ClickAsync();
        await Journey.WaitForUrlAsync(page, url => url.EndsWith("/settings#chat", StringComparison.Ordinal));
        await page.Locator("[data-settings-tab=account]").ClickAsync();
        await Journey.WaitForUrlAsync(page, url => url.EndsWith("/settings#account", StringComparison.Ordinal));

        Assert.Equal(length, await page.EvaluateAsync<int>("() => history.length"));
        Assert.EndsWith("/settings#account", page.Url);
    }

    [Fact]
    public async Task Tabs_are_keyboard_operable_and_the_chat_preview_follows_the_controls()
    {
        await using Journey session = await OpenAsync(app, "/settings");
        IPage page = session.Page;
        await page.Locator("[data-channel]").First.WaitForAsync();

        await page.Locator("[data-settings-tab=channels]").FocusAsync();
        await page.Keyboard.PressAsync("ArrowRight");
        await Assertions.Expect(page.Locator("[data-settings-tab=chat]")).ToBeFocusedAsync();
        await Assertions.Expect(page.Locator("[data-settings-panel=chat]")).ToBeVisibleAsync();

        ILocator preview = page.Locator("[data-chat-preview]");
        Assert.Equal(2, await preview.Locator("[data-chat-preview-row]").CountAsync());
        await page.Locator("[data-chat-badges]").UncheckAsync();
        await Assertions.Expect(preview).ToHaveAttributeAsync("data-badges", "false");
        await page.Locator("[data-chat-badges]").CheckAsync();
        await page.Locator("[data-chat-font-weight]").SelectOptionAsync(new SelectOptionValue { Label = "Bold" });
        await Assertions.Expect(preview).ToHaveAttributeAsync("style", new Regex("--sk-chat-font-weight: 700"));
    }

    [Theory]
    [InlineData(375, 812)]
    [InlineData(440, 900)]
    public async Task Channel_rows_keep_two_lines_at_phone_and_narrow_widths(int width, int height)
    {
        await using Journey session = await OpenAsync(app, "/settings");
        IPage page = session.Page;
        await page.SetViewportSizeAsync(width, height);
        ILocator row = page.Locator("[data-channel]").First;
        await row.WaitForAsync();

        double rowHeight = await row.EvaluateAsync<double>("e => e.getBoundingClientRect().height");
        double nameBottom = await row.Locator("[data-channel-name]").EvaluateAsync<double>("e => e.getBoundingClientRect().bottom");
        double metaTop = await row.Locator("[data-channel-detail]").EvaluateAsync<double>("e => e.getBoundingClientRect().top");

        Assert.True(rowHeight < 90, $"a two-line row, not {rowHeight}px tall");
        Assert.True(metaTop >= nameBottom - 2, "state, login and transport sit on the second line");
    }
}
