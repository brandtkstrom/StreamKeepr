using System.Globalization;
using Microsoft.Playwright;
using static StreamKeepr.E2E.LibraryJourneyTests;

namespace StreamKeepr.E2E;

/// <summary>
/// Deleting a row from a long column removes it in place: the rows after it shift up and the
/// column keeps its scroll position. The column needs more rows than fit, so this class seeds
/// its own disposable archive rather than mutating the shared library.
/// </summary>
[CaptureFailure]
[Trait("Category", "E2E")]
public sealed class DeleteScrollJourneyTests : IAsyncLifetime
{
    // Spread over the mock channels, enough for every column to scroll well past one screen.
    private const int ArchiveCount = 120;

    private readonly MockAppFixture _app = new(
        "delete-scroll",
        new Dictionary<string, string>
        {
            ["Mock__Seed__ScaleRecordings"] = ArchiveCount.ToString(CultureInfo.InvariantCulture),
            // Nothing re-renders the column while the scroll position is measured.
            ["Mock__Feed__Enabled"] = "false",
        });

    public Task InitializeAsync() => _app.InitializeAsync();

    public Task DisposeAsync() => _app.DisposeAsync();

    [Fact]
    public async Task Deleting_a_row_mid_column_keeps_the_scroll_position_and_focuses_the_next_row()
    {
        await using Journey session = await OpenAsync(_app);
        IPage page = session.Page;

        ILocator first = await LibraryHooks.RowAsync(page);
        Assert.NotNull(first);
        ILocator body = page.Locator($"{LibraryHooks.Column} [data-column-body]");

        // Scroll to the middle of the column, then pick the first deletable row well inside the
        // visible area, with a row after it to take its place.
        int scrollTop = await body.EvaluateAsync<int>("""
            b => {
              b.scrollTop = Math.round((b.scrollHeight - b.clientHeight) / 2);
              return b.scrollTop;
            }
            """);
        Assert.True(scrollTop > 0, "the column scrolls");
        string[] ids = await body.EvaluateAsync<string[]>("""
            b => {
              const top = b.getBoundingClientRect().top + 80;
              const rows = [...b.querySelectorAll('a[data-recording-id]')];
              const index = rows.findIndex(r => r.getBoundingClientRect().top > top
                && r.parentElement.querySelector('[data-row-delete]')?.getAttribute('aria-disabled') !== 'true');
              return [rows[index].dataset.recordingId, rows[index + 1].dataset.recordingId];
            }
            """);
        string deletedId = ids[0];
        string nextId = ids[1];

        ILocator item = page.Locator($"{LibraryHooks.Column} [role=listitem]",
            new() { Has = page.Locator($"a[data-recording-id='{deletedId}']") });
        await item.Locator("button[data-row-delete]").ClickAsync();
        await Feedback.Dialog(page, "Delete recording?").WaitForAsync();
        await page.Locator("[data-delete-confirm]").ClickAsync();

        await Feedback.Snackbar(page, "Recording deleted").WaitForAsync();
        await page.Locator($"{LibraryHooks.Drawer} a[data-recording-id='{deletedId}']")
            .WaitForAsync(new() { State = WaitForSelectorState.Detached });

        // Once focus has moved on and the collapse (150 ms) is over, the column has not jumped:
        // the row was removed in place...
        await page.WaitForFunctionAsync("() => document.activeElement?.matches('a[data-recording-id]')");
        await page.WaitForTimeoutAsync(300);
        Assert.Equal(scrollTop, await body.EvaluateAsync<int>("b => Math.round(b.scrollTop)"));
        // ...and focus is on the row that took the deleted one's place.
        await Assertions.Expect(page.Locator($"{LibraryHooks.Drawer} a[data-recording-id='{nextId}']"))
            .ToBeFocusedAsync();
    }
}
