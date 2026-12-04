using Microsoft.Playwright;
using static StreamKeepr.E2E.LibraryJourneyTests;

namespace StreamKeepr.E2E;

/// <summary>
/// Home's rows scroll sideways only. A row's horizontal scroll makes the browser treat its
/// vertical overflow as scrollable too, so a card taller than the row would bring a vertical
/// scrollbar. Every row, the Expiring soon row with its Keep buttons included, fits its cards
/// and clips vertically, on a desktop and on a phone. Retention changes stored state, so this
/// class owns a disposable app.
/// </summary>
[CaptureFailure]
[Trait("Category", "E2E")]
public sealed class HomeRowOverflowJourneyTests : IAsyncLifetime
{
    private static readonly ViewportSize Desktop = new() { Width = 1280, Height = 820 };
    private static readonly ViewportSize Phone = new() { Width = 375, Height = 812 };

    private readonly MockAppFixture _app = new("home-row-overflow");

    public Task InitializeAsync() => _app.InitializeAsync();

    public Task DisposeAsync() => _app.DisposeAsync();

    [Fact]
    public async Task No_row_scrolls_vertically_on_a_desktop_or_a_phone()
    {
        await using (Journey setup = await OpenAsync(_app))
            await ExpireEverySessionAsync(setup);

        foreach (ViewportSize viewport in new[] { Desktop, Phone })
        {
            await using Journey session = await OpenAsync(_app, viewport: viewport, hasTouch: viewport == Phone);
            IPage page = session.Page;
            await session.GotoAsync(_app.BaseUrl, JourneyReady.Shell);
            await page.Locator("[data-expiring-row] a[data-recording-id]").First.WaitForAsync();
            await HomeRows.Cards(HomeRows.Now(page)).First.WaitForAsync();
            await HomeRows.Cards(HomeRows.Recent(page)).First.WaitForAsync();

            RowMetrics[] rows = await page.Locator("[data-home-rows] ul").EvaluateAllAsync<RowMetrics[]>("""
                rows => rows.map(row => ({
                  row: row.getAttribute('aria-labelledby'),
                  overflowY: getComputedStyle(row).overflowY,
                  scrollHeight: row.scrollHeight,
                  clientHeight: row.clientHeight,
                }))
                """);
            Assert.Equal(3, rows.Length);
            foreach (RowMetrics row in rows)
            {
                Assert.True(row.ScrollHeight <= row.ClientHeight, $"at {viewport.Width}px the cards overflow the row: {row}");
                Assert.True(row.OverflowY == "hidden", $"at {viewport.Width}px the row can scroll vertically: {row}");
            }
        }
    }

    // One day makes every seeded recording already expired, and the sweep that would delete them
    // runs an hour after startup: every complete session shows in Expiring soon, with Keep.
    private async Task ExpireEverySessionAsync(Journey session)
    {
        IPage page = session.Page;
        await session.GotoAsync($"{_app.BaseUrl}/settings#recordings", JourneyReady.Shell);
        await page.Locator("[data-retention-toggle]").CheckAsync();
        await page.Locator("[data-retention-days]").FillAsync("1");
        await page.Locator("[data-retention-save]").ClickAsync();
        await page.Locator("[data-retention-confirm]").ClickAsync();
        await Assertions.Expect(page.Locator("[data-retention-help]"))
            .ToContainTextAsync("deleted 1 day after they end");
    }

    private sealed class RowMetrics
    {
        public string Row { get; set; } = "";

        public string OverflowY { get; set; } = "";

        public int ScrollHeight { get; set; }

        public int ClientHeight { get; set; }

        public override string ToString() =>
            $"{Row}: overflow-y {OverflowY}, scrollHeight {ScrollHeight}, clientHeight {ClientHeight}";
    }
}
