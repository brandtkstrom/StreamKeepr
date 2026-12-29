using Microsoft.Playwright;
using static StreamKeepr.E2E.LibraryJourneyTests;

namespace StreamKeepr.E2E;

[CaptureFailure]
[Trait("Category", "E2E")]
public sealed class ExpiringSoonJourneyTests : IAsyncLifetime
{
    // Retention and Keep change stored state, so this class owns a disposable app. The timed feed is
    // off because it reopens, ends and deletes finished recordings, which moves cards in and out of
    // the row while the test counts them.
    private readonly MockAppFixture _app = new("expiring", new Dictionary<string, string>
    {
        ["Mock__Feed__Enabled"] = "false",
    });

    public Task InitializeAsync() => _app.InitializeAsync();

    public Task DisposeAsync() => _app.DisposeAsync();

    [Fact]
    public async Task An_expiring_session_shows_in_the_row_and_keeping_every_card_removes_the_row()
    {
        await using Journey session = await OpenAsync(_app);
        IPage page = session.Page;
        ILocator row = page.Locator("[data-expiring-row]");

        // Retention off: Home has no row and no heading.
        await session.GotoAsync(_app.BaseUrl, JourneyReady.Shell);
        await page.Locator("[data-home-rows]").WaitForAsync();
        Assert.Equal(0, await row.CountAsync());
        Assert.Equal(0, await page.GetByRole(AriaRole.Heading, new() { Name = "Expiring soon" }).CountAsync());

        // One day makes every seeded recording already expired, and the sweep that would delete
        // them next runs an hour after startup: they all qualify for the row until kept.
        await session.GotoAsync($"{_app.BaseUrl}/settings#recordings", JourneyReady.Shell);
        await page.Locator("[data-retention-toggle]").CheckAsync();
        await page.Locator("[data-retention-days]").FillAsync("1");
        await page.Locator("[data-retention-save]").ClickAsync();
        await page.Locator("[data-retention-confirm]").ClickAsync();
        await Assertions.Expect(page.Locator("[data-retention-help]"))
            .ToContainTextAsync("deleted 1 day after they end");

        await session.GotoAsync(_app.BaseUrl, JourneyReady.Shell);
        await row.WaitForAsync();
        ILocator cards = row.Locator("a[data-recording-id]");
        int total = await cards.CountAsync();
        Assert.True(total > 0);
        Assert.Contains("Deleting soon", await cards.First.Locator("[data-card-meta]").InnerTextAsync());
        await Assertions.Expect(row.Locator("[data-card-keep]")).ToHaveCountAsync(total);
        await new LibraryJourneyTests(_app).AssertAxeCleanAsync(page, "home-expiring-signed-in");

        // Signed out: the row stays, with no Keep.
        await page.GetByRole(AriaRole.Button, new() { Name = "Twitch account: Mock Admin" }).ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = "Disconnect" }).ClickAsync();
        await page.Locator("a[data-auth-state='disconnected']").WaitForAsync(new() { Timeout = 15_000 });
        await row.WaitForAsync();
        await Assertions.Expect(row.Locator("[data-card-keep]")).ToHaveCountAsync(0);
        await new LibraryJourneyTests(_app).AssertAxeCleanAsync(page, "home-expiring-signed-out");
        await page.Locator("a[data-auth-state='disconnected']").ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Twitch account: Mock Admin" })
            .WaitForAsync(new() { Timeout = 15_000 });

        // Signing in is a full page load, and the prerendered page already shows the account
        // button and every Keep. A Keep clicked before the new circuit is interactive is lost.
        await session.WaitForShellAsync();

        // Keep every card: each leaves the row without a navigation, and the last takes the row.
        string home = page.Url;
        for (int remaining = total; remaining > 0; remaining--)
        {
            await row.Locator("[data-card-keep]").First.ClickAsync();
            if (remaining > 1)
                await Assertions.Expect(cards).ToHaveCountAsync(remaining - 1);
        }

        await row.WaitForAsync(new() { State = WaitForSelectorState.Detached });
        Assert.Equal(home, page.Url);
        Assert.Equal(0, await page.GetByRole(AriaRole.Heading, new() { Name = "Expiring soon" }).CountAsync());
    }
}
