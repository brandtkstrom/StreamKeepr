using AngleSharp.Dom;
using Bunit;
using StreamKeepr.Components.Features.Library;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

public sealed class RecordingRowExpiryTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_row_inside_the_expiry_window_appends_the_countdown()
    {
        await using BunitContext context = CreateContext();

        IRenderedComponent<RecordingRow> cut = Render(context, Recording() with { ExpiresAt = Now.AddHours(5) });

        Assert.Equal("12:00 PM · 2h 14m · Expires in 5h", cut.Find("[data-row-meta]").TextContent);
        // The meta line is part of the link's name, so the phrase is not visual only.
        Assert.Contains("Expires in 5h", cut.Find("a").AccessibleName());
    }

    [Fact]
    public async Task A_row_outside_the_expiry_window_shows_no_expiry_text()
    {
        await using BunitContext context = CreateContext();

        IRenderedComponent<RecordingRow> cut = Render(context, Recording() with { ExpiresAt = Now.AddHours(25) });

        Assert.Equal("12:00 PM · 2h 14m", cut.Find("[data-row-meta]").TextContent);
        Assert.DoesNotContain("Expires in", cut.Find("a").AccessibleName());
    }

    [Fact]
    public async Task A_kept_row_shows_no_expiry_text()
    {
        await using BunitContext context = CreateContext();

        IRenderedComponent<RecordingRow> cut = Render(
            context, Recording() with { ExpiresAt = null, IsKept = true });

        Assert.Equal("12:00 PM · 2h 14m", cut.Find("[data-row-meta]").TextContent);
        Assert.DoesNotContain("Expires in", cut.Find("a").AccessibleName());
        Assert.Equal("Kept", cut.Find("[data-kept-badge]").TextContent.Trim());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_seen_row_says_so_in_its_label_and_its_name(bool seen)
    {
        await using BunitContext context = CreateContext();

        IRenderedComponent<RecordingRow> cut = Render(context, Recording() with { IsSeen = seen });

        Assert.Equal(seen ? 1 : 0, cut.FindAll("[data-seen-badge]").Count);
        Assert.Equal(seen, cut.Find("a").AccessibleName().Contains("Seen", StringComparison.Ordinal));
    }

    private static BunitContext CreateContext()
    {
        var context = new BunitContext();
        context.Services.AddStreamKeeprMudServices();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static IRenderedComponent<RecordingRow> Render(BunitContext context, RecordingView recording) =>
        context.Render<RecordingRow>(parameters => parameters
            .Add(row => row.Recording, recording)
            .Add(row => row.TimeZone, TimeZoneInfo.Utc)
            .Add(row => row.Now, Now));

    private static RecordingView Recording() =>
        new(
            "r1",
            "ann",
            "Title",
            "Food",
            new DateTimeOffset(2026, 11, 11, 12, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 11, 11, 14, 0, 0, TimeSpan.Zero),
            8047,
            RecordingState.Saved,
            SegmentCount: 1342,
            PartCount: 1,
            SizeBytes: 10_522_669_875,
            ThumbnailUrl: null,
            PlaylistUrl: "/media/ann/r1/index.m3u8",
            ResumeSec: null,
            Chapters: []);
}
