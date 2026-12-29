using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Components.Features.Details;
using StreamKeepr.Components.Features.Player;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

public sealed class RecordingExportTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_signed_in_admin_starts_an_export_and_sees_it_queued_then_running()
    {
        await using BunitContext context = CreateContext(out TestExportService exports, signedIn: true);
        var popovers = context.Render<MudBlazor.MudPopoverProvider>();
        IRenderedComponent<RecordingDetails> cut = Render(context, Recording("r1"));
        Assert.Empty(cut.FindAll("[data-export-row]"));

        MoreActions.Item(context, cut, "data-export", popovers).Click();

        cut.WaitForAssertion(() => Assert.Single(exports.Starts));
        (string recordingId, var user) = Assert.Single(exports.Starts);
        Assert.Equal("r1", recordingId);
        Assert.Equal("mock_admin", user.Identity?.Name);
        cut.WaitForAssertion(() =>
            Assert.Equal("Queued — waiting for another export", cut.Find("[data-export-row] [role='status']").TextContent));
        Assert.Equal("true", MoreActions.Item(context, cut, "data-export", popovers).GetAttribute("aria-disabled"));

        await cut.InvokeAsync(() => exports.Set(new ExportJob("e1", "r1", ExportState.Running, 0.42, null, null)));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Exporting…", cut.Find("[data-export-row] [role='status']").TextContent);
            var bar = cut.Find("[role='progressbar']");
            Assert.Equal("42", bar.GetAttribute("aria-valuenow"));
            Assert.Equal("42%", bar.GetAttribute("aria-valuetext"));
            Assert.Equal("0", bar.GetAttribute("aria-valuemin"));
            Assert.Equal("100", bar.GetAttribute("aria-valuemax"));
        });
    }

    [Fact]
    public async Task Success_shows_a_download_link_and_one_snackbar()
    {
        await using BunitContext context = CreateContext(out TestExportService exports, signedIn: true);
        var popovers = context.Render<MudBlazor.MudPopoverProvider>();
        IRenderedComponent<RecordingDetails> cut = Render(context, Recording("r1"));
        MoreActions.Item(context, cut, "data-export", popovers).Click();
        MudBlazor.ISnackbar snackbars = context.Services.GetRequiredService<MudBlazor.ISnackbar>();

        await cut.InvokeAsync(() => exports.Set(new ExportJob("e1", "r1", ExportState.Succeeded, 1, "ann_x.mp4", null)));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("MP4 ready · ann_x.mp4", cut.Find("[data-export-row] [role='status']").TextContent);
            var download = cut.Find("a[data-export-download]");
            Assert.Equal("/api/exports/e1/download", download.GetAttribute("href"));
            Assert.Equal("false", download.GetAttribute("data-enhance-nav"));
        });
        Assert.Equal("Export ready", snackbars.CurrentMessage());
        Assert.Equal("false", MoreActions.Item(context, cut, "data-export", popovers).GetAttribute("aria-disabled"));

        snackbars.Dismiss();
        await cut.InvokeAsync(() => exports.Set(new ExportJob("e1", "r1", ExportState.Succeeded, 1, "ann_x.mp4", null)));
        Assert.Null(snackbars.CurrentMessage());
    }

    [Fact]
    public async Task The_row_rehydrates_from_find_by_recording_and_never_shows_another_recordings_job()
    {
        await using BunitContext context = CreateContext(out TestExportService exports, signedIn: true);
        exports.Set(new ExportJob("e7", "r1", ExportState.Running, 0.5, null, null));

        IRenderedComponent<RecordingDetails> cut = Render(context, Recording("r1"));
        Assert.Equal("Exporting…", cut.Find("[data-export-row] [role='status']").TextContent);

        cut.Render(p => p.Add(c => c.Recording, Recording("r2")));

        Assert.Empty(cut.FindAll("[data-export-row]"));
        Assert.Equal("false", MoreActions.Item(context, cut, "data-export").GetAttribute("aria-disabled"));
    }

    [Fact]
    public async Task Export_is_disabled_while_live_with_an_explanation()
    {
        await using BunitContext context = CreateContext(out TestExportService exports, signedIn: true);

        IRenderedComponent<RecordingDetails> cut = Render(context, Recording("r1", RecordingState.Recording));

        IElement item = MoreActions.Item(context, cut, "data-export");
        Assert.Equal("true", item.GetAttribute("aria-disabled"));
        Assert.Contains("Available when the recording finishes", item.TextContent);
        Assert.Empty(exports.Starts);
    }

    [Fact]
    public async Task Signed_out_the_export_item_is_disabled_in_the_public_menu()
    {
        await using BunitContext context = CreateContext(out _, signedIn: false);

        IRenderedComponent<RecordingDetails> cut = Render(context, Recording("r1"));

        IElement item = MoreActions.Item(context, cut, "data-export");
        Assert.Equal("true", item.GetAttribute("aria-disabled"));
        IElement wrapper = item.ParentElement!;
        Assert.Equal("group", wrapper.GetAttribute("role"));
        Assert.Equal("0", wrapper.GetAttribute("tabindex"));
        Assert.Equal(
            "Connect Twitch to use this",
            wrapper.QuerySelector($"[role='tooltip']")!.TextContent);
        Assert.Empty(cut.FindAll("[data-requires-twitch] [inert] button[aria-label='More actions']"));
    }

    [Fact]
    public async Task A_refused_start_shows_the_service_message()
    {
        await using BunitContext context = CreateContext(out TestExportService exports, signedIn: true);
        var popovers = context.Render<MudBlazor.MudPopoverProvider>();
        exports.StartFailure = _ => new InvalidOperationException("The recording can be exported when it finishes.");
        IRenderedComponent<RecordingDetails> cut = Render(context, Recording("r1"));

        MoreActions.Item(context, cut, "data-export", popovers).Click();

        cut.WaitForAssertion(() => Assert.Equal(
            "The recording can be exported when it finishes.",
            context.Services.GetRequiredService<MudBlazor.ISnackbar>().CurrentMessage()));
        Assert.Empty(cut.FindAll("[data-export-row]"));
    }

    [Fact]
    public async Task Queued_and_running_jobs_offer_cancel_which_ends_in_cancelled_with_retry_and_no_snackbar()
    {
        await using BunitContext context = CreateContext(out TestExportService exports, signedIn: true);
        IRenderedComponent<RecordingDetails> cut = Render(context, Recording("r1"));
        MoreActions.Item(context, cut, "data-export").Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("button[data-export-cancel]")));
        await cut.InvokeAsync(() => exports.Set(new ExportJob("e1", "r1", ExportState.Running, 0.3, null, null)));

        cut.WaitForAssertion(() => cut.Find("button[data-export-cancel]").Click());

        (string id, var user) = Assert.Single(exports.Cancels);
        Assert.Equal("e1", id);
        Assert.Equal("mock_admin", user.Identity?.Name);
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Export cancelled", cut.Find("[data-export-row] [role='status']").TextContent);
            Assert.NotNull(cut.Find("button[data-export-retry]"));
            Assert.Empty(cut.FindAll("button[data-export-cancel]"));
        });
        Assert.Null(context.Services.GetRequiredService<MudBlazor.ISnackbar>().CurrentMessage());

        cut.Find("button[data-export-retry]").Click();

        cut.WaitForAssertion(() => Assert.Equal(2, exports.Starts.Count));
        cut.WaitForAssertion(() =>
            Assert.Equal("Queued — waiting for another export", cut.Find("[data-export-row] [role='status']").TextContent));
    }

    [Fact]
    public async Task A_cancel_that_loses_the_race_with_completion_is_ignored()
    {
        await using BunitContext context = CreateContext(out TestExportService exports, signedIn: true);
        exports.Set(new ExportJob("e1", "r1", ExportState.Running, 0.9, null, null));
        IRenderedComponent<RecordingDetails> cut = Render(context, Recording("r1"));
        exports.CancelFailure = _ =>
        {
            exports.Set(new ExportJob("e1", "r1", ExportState.Succeeded, 1, "x.mp4", null));
            return new InvalidOperationException("The export has already finished.");
        };
        MudBlazor.ISnackbar snackbars = context.Services.GetRequiredService<MudBlazor.ISnackbar>();

        cut.Find("button[data-export-cancel]").Click();

        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("a[data-export-download]")));
        // The finished job announces itself; the refused cancel adds nothing.
        Assert.Equal("Export ready", snackbars.CurrentMessage());
    }

    [Fact]
    public async Task A_failed_export_shows_the_safe_message_with_retry()
    {
        await using BunitContext context = CreateContext(out TestExportService exports, signedIn: true);
        var popovers = context.Render<MudBlazor.MudPopoverProvider>();
        IRenderedComponent<RecordingDetails> cut = Render(context, Recording("r1"));
        MoreActions.Item(context, cut, "data-export", popovers).Click();

        await cut.InvokeAsync(() => exports.Set(
            new ExportJob("e1", "r1", ExportState.Failed, 0.2, null, "The export could not be completed.")));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("The export could not be completed.", cut.Find("[data-export-row] [role='status']").TextContent);
            Assert.NotNull(cut.Find("button[data-export-retry]"));
        });
        Assert.Equal("Export failed", context.Services.GetRequiredService<MudBlazor.ISnackbar>().CurrentMessage());
        Assert.Equal("false", MoreActions.Item(context, cut, "data-export", popovers).GetAttribute("aria-disabled"));
    }

    [Fact]
    public async Task Incompatible_parts_explain_why_offer_no_retry_and_keep_export_disabled()
    {
        await using BunitContext context = CreateContext(out TestExportService exports, signedIn: true);
        exports.Set(new ExportJob("e1", "r1", ExportState.Failed, 0, null, ExportService.IncompatibleParts));

        IRenderedComponent<RecordingDetails> cut = Render(context, Recording("r1"));

        Assert.Equal(
            "This recording's parts cannot be joined into one MP4.",
            cut.Find("[data-export-row] [role='status']").TextContent);
        Assert.Empty(cut.FindAll("button[data-export-retry]"));
        IElement item = MoreActions.Item(context, cut, "data-export");
        Assert.Equal("true", item.GetAttribute("aria-disabled"));
        Assert.Contains(
            "Its parts use different video settings, so one MP4 is not possible",
            item.TextContent);
    }

    private static IRenderedComponent<RecordingDetails> Render(BunitContext context, RecordingView recording) =>
        context.Render<RecordingDetails>(p => p.Add(c => c.Recording, recording));

    private static BunitContext CreateContext(out TestExportService exports, bool signedIn)
    {
        var context = new BunitContext();
        context.Services.AddStreamKeeprMudServices();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLogging();
        context.Services.AddSingleton<IClientStateStore>(new TestClientStateStore());
        context.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        context.Services.AddScoped<ViewerClock>();
        context.Services.AddScoped<UiPreferences>();
        context.Services.AddScoped<ViewerPanelState>();
        context.Services.AddSingleton<IViewingStore>(new TestViewingStore());
        context.Services.AddScoped<CurrentViewer>();
        context.Services.AddScoped<StreamKeepr.Components.Features.Player.PlayerBridge>();
        exports = new TestExportService();
        context.Services.AddSingleton<IExportService>(exports);
        context.Services.AddSingleton<IChannelsView>(new TestChannelsView());
        context.Services.AddSingleton<IRecordingAdmin>(new TestRecordingAdmin());
        BunitAuthorizationContext auth = context.AddAuthorization();
        if (signedIn)
            auth.SetAuthorized("mock_admin");
        else
            auth.SetNotAuthorized();
        return context;
    }

    private static RecordingView Recording(string id, RecordingState state = RecordingState.Saved) =>
        new(id, "ann", "Title", "Food", Now.AddHours(-2), Now.AddHours(-1), 3600, state, 10, 1, 1024,
            null, $"/media/ann/{id}/index.m3u8", null, []);
}
