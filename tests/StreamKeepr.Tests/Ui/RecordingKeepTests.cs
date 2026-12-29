using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Components.Features.Details;
using StreamKeepr.Components.Features.Home;
using StreamKeepr.Components.Features.Library;
using StreamKeepr.Components.Features.Player;
using StreamKeepr.Components.Primitives;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

public sealed class RecordingKeepTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_signed_out_viewer_sees_no_keep_action_in_the_menu()
    {
        await using BunitContext context = CreateContext(out _, signedIn: false);
        context.Render<MudBlazor.MudDialogProvider>();
        var popovers = context.Render<MudBlazor.MudPopoverProvider>();
        var cut = RenderDetails(context, Recording());

        MoreActions.Item(context, cut, "data-delete", popovers);

        Assert.Empty(popovers.FindAll("[data-keep]"));
    }

    [Theory]
    [InlineData(false, false, "Mark as seen")]
    [InlineData(true, false, "Mark as unseen")]
    [InlineData(false, true, "Mark as seen")]
    public async Task Any_viewer_marks_a_recording_seen_or_unseen_from_the_menu(bool seen, bool open, string label)
    {
        await using BunitContext context = CreateContext(out _, signedIn: false);
        var viewing = (TestViewingStore)context.Services.GetRequiredService<IViewingStore>();
        if (seen)
            viewing.Seen.Add((Viewer.SignedOut, "r1"));
        context.Render<MudBlazor.MudDialogProvider>();
        RecordingView recording = Recording() with { IsSeen = seen };
        var cut = RenderDetails(context, open ? recording with { State = RecordingState.Recording } : recording);

        var item = MoreActions.Item(context, cut, "data-mark-seen");
        Assert.Equal(label, item.TextContent.Trim());
        item.Click();

        cut.WaitForAssertion(() => Assert.Equal(!seen, viewing.IsSeen(Viewer.SignedOut, "r1")));
    }

    [Fact]
    public async Task An_admin_keeps_a_recording_from_the_menu()
    {
        await using BunitContext context = CreateContext(out TestRecordingAdmin admin, signedIn: true);
        context.Render<MudBlazor.MudDialogProvider>();
        var cut = RenderDetails(context, Recording());

        var item = MoreActions.Item(context, cut, "data-keep");
        Assert.Contains("Keep", item.TextContent);
        Assert.DoesNotContain("Stop keeping", item.TextContent);
        item.Click();

        cut.WaitForAssertion(() => Assert.Single(admin.Keeps));
        var (id, kept, user) = Assert.Single(admin.Keeps);
        Assert.Equal("r1", id);
        Assert.True(kept);
        Assert.True(user.Identity!.IsAuthenticated);
    }

    [Fact]
    public async Task An_admin_un_keeps_a_kept_recording_and_everyone_sees_the_badge_but_no_expiry()
    {
        await using BunitContext context = CreateContext(out TestRecordingAdmin admin, signedIn: true);
        context.Render<MudBlazor.MudDialogProvider>();
        var cut = RenderDetails(context, Recording() with { IsKept = true });

        Assert.Equal("Kept", cut.Find("[data-kept-badge]").TextContent.Trim());
        Assert.Empty(cut.FindAll("[data-details-expiry]"));
        var item = MoreActions.Item(context, cut, "data-keep");
        Assert.Contains("Stop keeping", item.TextContent);
        item.Click();

        cut.WaitForAssertion(() => Assert.False(Assert.Single(admin.Keeps).Kept));
    }

    [Fact]
    public async Task A_signed_out_viewer_sees_the_kept_badge()
    {
        await using BunitContext context = CreateContext(out _, signedIn: false);

        var cut = RenderDetails(context, Recording() with { IsKept = true });

        Assert.Equal("Kept", cut.Find("[data-kept-badge]").TextContent.Trim());
    }

    [Fact]
    public async Task An_unkept_recording_shows_no_badge()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);

        Assert.Empty(RenderDetails(context, Recording()).FindAll("[data-kept-badge]"));
    }

    [Fact]
    public async Task Keep_is_offered_on_an_open_session_where_delete_is_not()
    {
        await using BunitContext context = CreateContext(out TestRecordingAdmin admin, signedIn: true);
        context.Render<MudBlazor.MudDialogProvider>();
        var popovers = context.Render<MudBlazor.MudPopoverProvider>();
        var cut = RenderDetails(context, Recording(RecordingState.Recording));

        Assert.Equal("true", MoreActions.Item(context, cut, "data-delete", popovers).GetAttribute("aria-disabled"));
        var keep = MoreActions.Item(context, cut, "data-keep", popovers);
        Assert.Equal("false", keep.GetAttribute("aria-disabled"));
        keep.Click();

        cut.WaitForAssertion(() => Assert.True(Assert.Single(admin.Keeps).Kept));
    }

    [Fact]
    public async Task A_failed_keep_says_so_and_a_session_that_ended_asks_to_reconnect()
    {
        await using BunitContext context = CreateContext(
            out TestRecordingAdmin admin, out MudBlazor.ISnackbar snackbars, signedIn: true);
        context.Render<MudBlazor.MudDialogProvider>();
        var cut = RenderDetails(context, Recording());
        admin.KeepFailure = new UnauthorizedAccessException();

        MoreActions.Item(context, cut, "data-keep").Click();

        cut.WaitForAssertion(() => Assert.Contains("Reconnect", snackbars.CurrentMessage()));
    }

    [Fact]
    public async Task Deleting_a_kept_recording_says_it_is_kept_and_deletion_stays_possible()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        var dialogs = context.Render<MudBlazor.MudDialogProvider>();
        var cut = RenderDetails(context, Recording() with { IsKept = true });

        MoreActions.Item(context, cut, "data-delete").Click();

        dialogs.WaitForAssertion(() => Assert.True(dialogs.HasOpenDialog("Delete recording?")));
        Assert.Equal(
            "This recording is kept; deleting it still removes it permanently.",
            dialogs.Find("[data-delete-kept]").TextContent.Trim());
        Assert.Null(dialogs.Find("[data-delete-confirm]").GetAttribute("disabled"));
    }

    [Fact]
    public async Task The_delete_dialog_for_an_unkept_recording_has_no_kept_note()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        var dialogs = context.Render<MudBlazor.MudDialogProvider>();
        var cut = RenderDetails(context, Recording());

        MoreActions.Item(context, cut, "data-delete").Click();

        dialogs.WaitForAssertion(() => Assert.True(dialogs.HasOpenDialog("Delete recording?")));
        Assert.Empty(dialogs.FindAll("[data-delete-kept]"));
    }

    [Fact]
    public async Task A_row_shows_the_badge_to_everyone_and_the_keep_button_only_when_allowed()
    {
        await using BunitContext context = CreateContext(out _, signedIn: false);
        RecordingView kept = Recording() with { IsKept = true };

        var viewer = RenderRow(context, kept, canKeep: false);
        var admin = RenderRow(context, kept, canKeep: true);
        var unkept = RenderRow(context, Recording(), canKeep: true);

        Assert.Equal("Kept", viewer.Find("[data-kept-badge]").TextContent.Trim());
        Assert.Empty(viewer.FindAll("[data-row-keep]"));
        Assert.Equal("Stop keeping recording: Title", admin.Find("[data-row-keep]").GetAttribute("aria-label"));
        Assert.Null(admin.Find("[data-row-keep]").GetAttribute("aria-pressed"));
        Assert.Equal("Keep recording: Title", unkept.Find("[data-row-keep]").GetAttribute("aria-label"));
        Assert.Null(unkept.Find("[data-row-keep]").GetAttribute("aria-pressed"));
        // Fill shows the "on" state only: filled (Rounded) when kept, outlined when not.
        Assert.Contains(admin.Find("[data-row-keep] svg path[d]").GetAttribute("d")!, MudBlazor.Icons.Material.Rounded.PushPin);
        Assert.Contains(unkept.Find("[data-row-keep] svg path[d]").GetAttribute("d")!, MudBlazor.Icons.Material.Outlined.PushPin);
        Assert.Empty(unkept.FindAll("[data-kept-badge]"));
    }

    [Fact]
    public async Task A_row_keep_button_asks_the_host_to_toggle_and_stays_available_on_an_open_session()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        var toggled = new List<RecordingView>();
        RecordingView open = Recording(RecordingState.Recording);

        var cut = context.Render<RecordingRow>(parameters => parameters
            .Add(row => row.Recording, open)
            .Add(row => row.CanKeep, true)
            .Add(row => row.DeleteBlockedReason, RecordingDelete.WhileLive)
            .Add(row => row.OnToggleKeep, view => toggled.Add(view)));
        cut.Find("[data-row-keep]").Click();

        Assert.Same(open, Assert.Single(toggled));
    }

    [Fact]
    public async Task A_card_shows_the_kept_badge()
    {
        await using BunitContext context = CreateContext(out _, signedIn: false);

        var kept = context.Render<RecordingCard>(parameters => parameters
            .Add(card => card.Recording, Recording() with { IsKept = true })
            .Add(card => card.StreamerName, "Ann")
            .Add(card => card.Now, Now));
        var plain = context.Render<RecordingCard>(parameters => parameters
            .Add(card => card.Recording, Recording())
            .Add(card => card.StreamerName, "Ann")
            .Add(card => card.Now, Now));

        Assert.Equal("Kept", kept.Find("[data-kept-badge]").TextContent.Trim());
        Assert.Contains("kept", kept.Find("a").TextContent);
        Assert.Empty(plain.FindAll("[data-kept-badge]"));
    }

    [Fact]
    public async Task A_recording_kept_by_its_channel_has_its_keep_action_disabled_everywhere()
    {
        await using BunitContext context = CreateContext(out TestRecordingAdmin admin, signedIn: true);
        context.Render<MudBlazor.MudDialogProvider>();
        RecordingView byChannel = Recording() with { IsKept = true, IsKeptByChannel = true };
        var toggled = new List<RecordingView>();

        var row = context.Render<RecordingRow>(parameters => parameters
            .Add(r => r.Recording, byChannel)
            .Add(r => r.CanKeep, true)
            .Add(r => r.OnToggleKeep, view => toggled.Add(view)));
        var card = context.Render<RecordingCard>(parameters => parameters
            .Add(c => c.Recording, byChannel)
            .Add(c => c.StreamerName, "Ann")
            .Add(c => c.Now, Now)
            .Add(c => c.CanKeep, true)
            .Add(c => c.OnKeep, view => toggled.Add(view)));
        row.Find("[data-row-keep]").Click();
        card.Find("[data-card-keep]").Click();
        var details = RenderDetails(context, byChannel);
        var item = MoreActions.Item(context, details, "data-keep");

        Assert.Equal("true", row.Find("[data-row-keep]").GetAttribute("aria-disabled"));
        Assert.Equal("Kept by channel recording: Title", row.Find("[data-row-keep]").GetAttribute("aria-label"));
        Assert.Equal("true", card.Find("[data-card-keep]").GetAttribute("aria-disabled"));
        Assert.Equal("true", item.GetAttribute("aria-disabled"));
        Assert.Contains("Kept by channel", item.TextContent);
        // The same single badge as any kept recording.
        Assert.Equal("Kept", row.Find("[data-kept-badge]").TextContent.Trim());
        Assert.Equal("Kept", details.Find("[data-kept-badge]").TextContent.Trim());
        Assert.Empty(toggled);
        Assert.Empty(admin.Keeps);
    }

    [Fact]
    public async Task The_shared_toggle_ignores_a_recording_kept_by_its_channel()
    {
        await using BunitContext context = CreateContext(out TestRecordingAdmin admin, out MudBlazor.ISnackbar snackbars, signedIn: true);
        RecordingView byChannel = Recording() with { IsKept = true, IsKeptByChannel = true };
        var authentication = Task.FromResult(new Microsoft.AspNetCore.Components.Authorization.AuthenticationState(
            new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity("test"))));

        await RecordingKeep.ToggleAsync(
            admin, authentication, byChannel, snackbars, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        Assert.Empty(admin.Keeps);
    }

    private static BunitContext CreateContext(out TestRecordingAdmin admin, bool signedIn) =>
        CreateContext(out admin, out _, signedIn);

    private static BunitContext CreateContext(
        out TestRecordingAdmin admin,
        out MudBlazor.ISnackbar snackbars,
        bool signedIn)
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
        context.Services.AddSingleton<IExportService>(new TestExportService());
        admin = new TestRecordingAdmin();
        context.Services.AddSingleton<IRecordingAdmin>(admin);
        context.Services.AddSingleton<IChannelsView>(new TestChannelsView());
        BunitAuthorizationContext auth = context.AddAuthorization();
        if (signedIn)
            auth.SetAuthorized("mock_admin");
        else
            auth.SetNotAuthorized();
        snackbars = context.Services.GetRequiredService<MudBlazor.ISnackbar>();
        return context;
    }

    private static IRenderedComponent<RecordingDetails> RenderDetails(
        BunitContext context, RecordingView recording) =>
        context.Render<RecordingDetails>(parameters =>
            parameters.Add(component => component.Recording, recording));

    private static IRenderedComponent<RecordingRow> RenderRow(
        BunitContext context, RecordingView recording, bool canKeep) =>
        context.Render<RecordingRow>(parameters => parameters
            .Add(row => row.Recording, recording)
            .Add(row => row.CanKeep, canKeep));

    private static RecordingView Recording(RecordingState state = RecordingState.Saved) =>
        new(
            "r1",
            "ann",
            "Title",
            "Food",
            new DateTimeOffset(2026, 11, 11, 12, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 11, 11, 14, 0, 0, TimeSpan.Zero),
            8047,
            state,
            SegmentCount: 1342,
            PartCount: 1,
            SizeBytes: 10_522_669_875,
            ThumbnailUrl: null,
            PlaylistUrl: "/media/ann/r1/index.m3u8",
            ResumeSec: null,
            Chapters: []);
}
