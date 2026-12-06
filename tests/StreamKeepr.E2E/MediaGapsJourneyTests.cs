using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static StreamKeepr.E2E.LibraryJourneyTests;

namespace StreamKeepr.E2E;

[Collection(MockAppCollection.Name)]
[CaptureFailure]
[Trait("Category", "E2E")]
public sealed class MediaGapsJourneyTests(MockAppFixture app)
{
    private const string PartialRow = LibraryHooks.Row + "[data-state='partial']";

    [Fact]
    public async Task Multi_part_recording_shows_unrecorded_and_ad_break_seek_bar_cuts_and_tooltips()
    {
        await using Journey session = await OpenAsync(app);
        IPage page = session.Page;
        string id = await OpenMultiPartRecordingAsync(session);

        // Confirm the timeline endpoint exposes both the seeded ad break and the unrecorded gap.
        string timelineJson = await page.EvaluateAsync<string>(
            "async id => JSON.stringify(await (await fetch(`/api/recordings/${id}/timeline`)).json())", id);
        using JsonDocument timeline = JsonDocument.Parse(timelineJson);
        JsonElement root = timeline.RootElement;
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal("complete", root.GetProperty("state").GetString());
        JsonElement[] gaps = [.. root.GetProperty("mediaGaps").EnumerateArray()];
        JsonElement adGap = Assert.Single(gaps, g => g.GetProperty("kind").GetString() == "ad");
        JsonElement unrecordedGap = Assert.Single(gaps, g => g.GetProperty("kind").GetString() == "unrecorded");

        ILocator seek = page.Locator("[data-sk='seek']");
        ILocator adCut = page.Locator("[data-sk-cuts] [data-gap-kind='ad']");
        ILocator unrecordedCut = page.Locator("[data-sk-cuts] [data-gap-kind='unrecorded']");
        await Assertions.Expect(adCut).ToHaveCountAsync(1, new() { Timeout = 10_000 });
        await Assertions.Expect(unrecordedCut).ToHaveCountAsync(1, new() { Timeout = 10_000 });

        // The slider's aria-describedby lists every unmerged gap.
        string? describedBy = await seek.GetAttributeAsync("aria-describedby");
        Assert.False(string.IsNullOrWhiteSpace(describedBy));
        ILocator desc = page.Locator("[data-sk-gaps-desc]");
        await Assertions.Expect(desc).ToHaveAttributeAsync("id", describedBy!);
        await Assertions.Expect(desc).ToContainTextAsync("ad break");
        await Assertions.Expect(desc).ToContainTextAsync("not recorded");

        // Hovering over the unrecorded cut shows "Not recorded · <length>" in the seek tooltip.
        ILocator hoverTime = page.Locator("[data-sk='hover-time']");
        LocatorBoundingBoxResult unrecordedBox = (await unrecordedCut.BoundingBoxAsync())!;
        await page.Mouse.MoveAsync(
            unrecordedBox.X + (unrecordedBox.Width / 2),
            unrecordedBox.Y + (unrecordedBox.Height / 2));
        string expectedUnrecorded = $"Not recorded · {Timecode(unrecordedGap.GetProperty("seconds").GetDouble())}";
        await Assertions.Expect(hoverTime).ToContainTextAsync(expectedUnrecorded);

        // Hovering over the ad-break cut shows "Ad break · <length>" in the seek tooltip.
        LocatorBoundingBoxResult adBox = (await adCut.BoundingBoxAsync())!;
        await page.Mouse.MoveAsync(
            adBox.X + (adBox.Width / 2),
            adBox.Y + (adBox.Height / 2));
        string expectedAd = $"Ad break · {Timecode(adGap.GetProperty("seconds").GetDouble())}";
        await Assertions.Expect(hoverTime).ToContainTextAsync(expectedAd);

        await new LibraryJourneyTests(app).AssertAxeCleanAsync(page, "player-media-gaps-seek");
    }

    [Fact]
    public async Task Multi_part_recording_chart_playhead_matches_seek_bar_in_wall_time_after_gap()
    {
        await using Journey session = await OpenAsync(app);
        IPage page = session.Page;
        string id = await OpenMultiPartRecordingAsync(session);

        string timelineJson = await page.EvaluateAsync<string>(
            "async id => JSON.stringify(await (await fetch(`/api/recordings/${id}/timeline`)).json())", id);
        using JsonDocument timeline = JsonDocument.Parse(timelineJson);
        JsonElement[] pieces = [.. timeline.RootElement.GetProperty("pieces").EnumerateArray()];
        Assert.True(pieces.Length >= 3, $"Expected split pieces across ad break and part gap: {timelineJson}");

        // Pick a media position in the final piece (after both the ad break and the unrecorded gap).
        JsonElement lastPiece = pieces[^1];
        double pieceMediaStart = lastPiece.GetProperty("mediaStart").GetDouble();
        double pieceWallStart = lastPiece.GetProperty("wallStart").GetDouble();
        double pieceSeconds = lastPiece.GetProperty("seconds").GetDouble();
        double targetMedia = pieceMediaStart + (pieceSeconds * 0.5);
        double mediaDuration = await page.Locator("[data-sk='video']").EvaluateAsync<double>("v => v.duration");
        Assert.True(mediaDuration > pieceMediaStart, $"Expected duration > {pieceMediaStart}, got {mediaDuration}");

        // Open the viewer chart drawer via the byline chip and confirm both no-media bands and gap rows render.
        ILocator chip = page.Locator("[data-viewers-toggle]");
        await Assertions.Expect(chip).ToBeEnabledAsync(new() { Timeout = 10_000 });
        await chip.ClickAsync();

        ILocator panel = page.Locator("[data-viewers-panel]");
        ILocator chart = panel.GetByRole(AriaRole.Img, new() { NameRegex = new Regex("media gaps?") });
        await Assertions.Expect(chart).ToBeVisibleAsync(new() { Timeout = 10_000 });
        int unrecordedBands = await chart
            .Locator("[data-series='no-media'][data-gap-kind='unrecorded']")
            .CountAsync();
        Assert.True(unrecordedBands >= 1, $"Expected at least 1 unrecorded no-media band, got {unrecordedBands}");
        await Assertions.Expect(chart.Locator("[data-series='no-media'][data-gap-kind='ad']"))
            .ToHaveCountAsync(1);
        await Assertions.Expect(panel.Locator("[data-sk='rows-viewers'] tr[data-media-gap='unrecorded']"))
            .ToHaveCountAsync(1);
        await Assertions.Expect(panel.Locator("[data-sk='rows-viewers'] tr[data-media-gap='ad']"))
            .ToHaveCountAsync(1);

        // Keep playback paused so the playhead and interpolated viewer count stay fixed while
        // comparing the viewer tile, title-row chip, and Statistics Stream row.
        await page.Locator("[data-sk='video']").EvaluateAsync("v => { if (!v.paused) v.pause(); }");

        // Seek via the seek bar to targetMedia (in Part 2, after the gap).
        ILocator seek = page.Locator("[data-sk='seek']");
        LocatorBoundingBoxResult seekBox = (await seek.BoundingBoxAsync())!;
        float ratio = (float)Math.Clamp(targetMedia / mediaDuration, 0.05, 0.95);
        await page.Mouse.ClickAsync(
            seekBox.X + (seekBox.Width * ratio),
            seekBox.Y + (seekBox.Height / 2));

        await page.WaitForFunctionAsync(
            "([t, tol]) => Math.abs(document.querySelector('[data-sk=video]').currentTime - t) <= tol",
            new object[] { targetMedia, 2.5 },
            new PageWaitForFunctionOptions { Timeout = 10_000 });

        await page.Locator("[data-sk='video']").EvaluateAsync("v => { if (!v.paused) v.pause(); }");
        double actualMedia = await page.Locator("[data-sk='video']").EvaluateAsync<double>("v => v.currentTime");
        Assert.True(actualMedia >= pieceMediaStart, $"Expected seek to land in final piece (>= {pieceMediaStart}), got {actualMedia}");

        double expectedWall = pieceWallStart + (actualMedia - pieceMediaStart);
        Assert.True(expectedWall - actualMedia >= 60, $"Wall time ({expectedWall}) should exceed media time ({actualMedia}) after the gaps.");

        // Viewer tile, title-row chip, and Statistics Stream row must all agree on the wall-clock time and count.
        string expectedTimecode = Timecode(expectedWall);
        ILocator readout = panel.Locator("[data-sk='viewer-readout']");
        await Assertions.Expect(readout.Locator("[data-sk='viewer-at']"))
            .ToHaveTextAsync($"Viewers at {expectedTimecode}", new() { Timeout = 10_000 });
        string tileCount = (await readout.Locator("[data-sk='viewer-count']").TextContentAsync())!.Trim();
        Assert.Matches(@"^[\d,]+$", tileCount);

        await Assertions.Expect(chip.Locator("[data-sk='viewer-count-at']"))
            .ToHaveTextAsync(expectedTimecode);
        await Assertions.Expect(chip.Locator("[data-sk='viewer-count-value']"))
            .ToHaveTextAsync(tileCount);

        await page.Locator("[data-sk='stats']").ClickAsync();
        ILocator stream = page.Locator("[data-sk-player] [data-sk='stats-stream']");
        await Assertions.Expect(stream).ToBeVisibleAsync();
        await Assertions.Expect(stream.Locator("[data-sk='stream-at']"))
            .ToHaveTextAsync($"Viewers at {expectedTimecode}");
        await Assertions.Expect(stream.Locator("[data-sk='stream-viewers']"))
            .ToContainTextAsync($"{tileCount} · peak ");
        await page.Locator("[data-sk='stats-close']").ClickAsync();

        await new LibraryJourneyTests(app).AssertAxeCleanAsync(page, "player-media-gaps-chart");
    }

    private static async Task<string> OpenMultiPartRecordingAsync(Journey session)
    {
        IPage page = session.Page;
        ILocator row = await LibraryHooks.RowAsync(page, PartialRow, hasText: "Co-op horror night");
        string href = (await row.GetAttributeAsync("href"))!;
        string id = (await row.GetAttributeAsync("data-recording-id"))!;
        await session.GotoAsync(new Uri(new Uri(page.Url), href).ToString());
        await session.WaitForRecordingAsync(id);
        return id;
    }

    // Mirrors Ui/Format.Timecode and /js/timecode.js.
    private static string Timecode(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Floor(Math.Max(0, seconds)));
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes}:{time.Seconds:00}";
    }
}
