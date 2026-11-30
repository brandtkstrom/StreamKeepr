using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static StreamKeepr.E2E.LibraryJourneyTests;

namespace StreamKeepr.E2E;

[CaptureFailure]
[Trait("Category", "E2E")]
public sealed class KeepJourneyTests : IAsyncLifetime
{
    // Keeping changes a stored flag, so this class owns a disposable app like the delete journeys.
    private readonly MockAppFixture _app = new("keep");

    public Task InitializeAsync() => _app.InitializeAsync();

    public Task DisposeAsync() => _app.DisposeAsync();

    [Fact]
    public async Task An_admin_keeps_and_un_keeps_from_Details_and_the_badge_follows()
    {
        await using Journey session = await OpenAsync(_app);
        IPage page = session.Page;

        ILocator row = await LibraryHooks.RowAsync(page, LibraryHooks.Row, "Retro marathon");
        await session.OpenRecordingAsync(row);
        Assert.Equal(0, await page.Locator("[data-details-summary] [data-kept-badge]").CountAsync());

        ILocator keep = await TitleBlock.MenuItemAsync(page, "data-keep");
        Assert.Contains("Keep", await keep.InnerTextAsync());
        await keep.ClickAsync();

        await Feedback.Snackbar(page, "Recording kept").WaitForAsync();
        await Assertions.Expect(page.Locator("[data-details-summary] [data-kept-badge]")).ToHaveTextAsync("Kept");
        await new LibraryJourneyTests(_app).AssertAxeCleanAsync(page, "keep-details");

        ILocator unkeep = await TitleBlock.MenuItemAsync(page, "data-keep");
        Assert.Contains("Stop keeping", await unkeep.InnerTextAsync());
        await unkeep.ClickAsync();

        await Feedback.Snackbar(page, "Recording no longer kept").WaitForAsync();
        await page.Locator("[data-details-summary] [data-kept-badge]")
            .WaitForAsync(new() { State = WaitForSelectorState.Detached });
    }

    [Fact]
    public async Task A_row_keeps_from_the_library_and_stays_deletable()
    {
        await using Journey session = await OpenAsync(_app);
        IPage page = session.Page;

        ILocator target = await LibraryHooks.RowAsync(page, LibraryHooks.Row, "Chat picks the route");
        string id = (await target.GetAttributeAsync("data-recording-id"))!;
        ILocator item = page.Locator($"{LibraryHooks.Column} [role=listitem]", new() { Has = page.Locator($"a[data-recording-id='{id}']") });

        await item.Locator("button[data-row-keep]").ClickAsync();

        await Feedback.Snackbar(page, "Recording kept").WaitForAsync();
        await Assertions.Expect(item.Locator("[data-kept-badge]")).ToHaveTextAsync("Kept");
        await Assertions.Expect(item.Locator("button[data-row-keep]")).ToHaveAttributeAsync("aria-label", new Regex("^Stop keeping recording"));
        await new LibraryJourneyTests(_app).AssertAxeCleanAsync(page, "keep-library-row");

        await item.Locator("button[data-row-delete]").ClickAsync();
        await Feedback.Dialog(page, "Delete recording?").WaitForAsync();
        Assert.Contains("This recording is kept; deleting it still removes it permanently.",
            await page.Locator("[data-delete-kept]").InnerTextAsync());
        await page.Locator("[data-delete-cancel]").ClickAsync();
    }
}
