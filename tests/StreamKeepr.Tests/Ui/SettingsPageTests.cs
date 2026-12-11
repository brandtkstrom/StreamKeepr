using MudBlazor.Services;
using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Components.Features.Player;
using StreamKeepr.Components.Features.Settings;
using StreamKeepr.Components.Pages;
using StreamKeepr.Infrastructure.Runtime;
using StreamKeepr.Infrastructure.Twitch;
using StreamKeepr.Ui;
using Microsoft.JSInterop;
using NavigationHistory = StreamKeepr.Ui.NavigationHistory;

namespace StreamKeepr.Tests.Ui;

public sealed class SettingsPageTests
{
    [Fact]
    public async Task Signed_out_shows_the_connect_prompt_and_never_creates_the_channels_view()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: false);

        IRenderedComponent<Settings> cut = context.Render<Settings>();

        Assert.Contains("Connect Twitch to manage channels", cut.Find("[data-settings-signed-out]").TextContent);
        Assert.Equal(
            "/api/auth/twitch/login?returnUrl=%2Fsettings",
            cut.Find("[data-settings-signed-out] a[data-twitch-connect]").GetAttribute("href"));
        Assert.Empty(cut.FindAll("[data-channel-list]"));
        Assert.Equal(0, channels.AllReads);
        // Chat sync and badges are the viewer's own preferences, so they need no sign-in.
        Assert.Single(cut.FindAll("[data-chat-settings]"));
        Assert.Single(cut.FindAll("[data-chat-badges]"));
    }

    [Fact]
    public async Task The_account_avatar_falls_back_to_the_initial_without_a_profile_image()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true, accountImage: "");

        IRenderedComponent<Settings> cut = context.Render<Settings>();

        Assert.Empty(cut.FindAll("[data-settings-account] [data-avatar-image]"));
        Assert.Equal("M", cut.Find("[data-settings-account] [data-channel-color]").TextContent.Trim());
    }

    [Fact]
    public async Task Signed_in_shows_the_account_and_channels_with_their_states()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items =
        [
            new("ann", "Ann", null, true, false, ChannelRuntimeState.Recording, true, "EventSub connected"),
            new("bob", "Bob", null, true, true, ChannelRuntimeState.Paused, true, "EventSub connected"),
            new("cat", "Cat", null, true, false, ChannelRuntimeState.CoolingDown, true, "EventSub connected"),
        ];

        IRenderedComponent<Settings> cut = context.Render<Settings>();

        Assert.Equal("Mock Admin", cut.Find("[data-settings-account] [data-account-name]").TextContent);
        Assert.Equal("mock_admin", cut.Find("[data-settings-account] [data-account-login]").TextContent);
        Assert.Equal(AccountImage, cut.Find("[data-settings-account] [data-avatar-image]").GetAttribute("src"));
        Assert.Equal("/api/auth/logout", cut.Find("[data-settings-account] form").GetAttribute("action"));
        Assert.Equal(["ann", "bob", "cat"], cut.FindAll("[data-channel]").Select(r => r.GetAttribute("data-channel")));
        Assert.Equal(
            ["Rec", "Paused", "Cooling down"],
            cut.FindAll("[data-channel-state]").Select(chip => chip.TextContent.Trim()));
        // StatusChip's icon is MudChip SVG now, named by a hook (#176).
        Assert.Equal("pause", cut.Find("[data-channel='bob'] [data-channel-state]").GetAttribute("data-status-icon"));
    }

    [Theory]
    [InlineData(false, "Disconnect", "/settings")]
    [InlineData(true, "Sign out", "/signin?returnUrl=%2Fsettings&signedOut=true")]
    public async Task The_account_section_signs_out_as_the_account_menu_does(bool isPrivate, string label, string returnUrl)
    {
        await using BunitContext context = CreateContext(out _, signedIn: true, isPrivate: isPrivate);

        IRenderedComponent<Settings> cut = context.Render<Settings>();

        Assert.Equal(label, cut.Find("[data-settings-disconnect]").TextContent.Trim());
        Assert.Equal(returnUrl, cut.Find("[data-settings-account] form input[name='returnUrl']").GetAttribute("value"));
    }

    [Theory]
    [InlineData("/settings", "channels")]
    [InlineData("/settings#channels", "channels")]
    [InlineData("/settings#chat", "chat")]
    [InlineData("/settings#recordings", "recordings")]
    [InlineData("/settings#Recordings", "recordings")]
    [InlineData("/settings#account", "account")]
    [InlineData("/settings#twitch", "account")]
    [InlineData("/settings#unknown", "channels")]
    public async Task The_fragment_selects_the_tab_and_the_bare_page_opens_channels(string uri, string selected)
    {
        await using BunitContext context = CreateContext(out _, signedIn: true, baseUri: uri);

        IRenderedComponent<Settings> cut = context.Render<Settings>();

        Assert.Equal(["channels", "chat", "recordings", "account"], cut.FindAll("[role=tab]").Select(tab => tab.GetAttribute("data-settings-tab")));
        Assert.Equal(selected, Assert.Single(cut.FindAll("[role=tab][aria-selected=true]")).GetAttribute("data-settings-tab"));
        // One panel is visible at a time, and it is the selected tab's.
        Assert.Equal(selected, Assert.Single(cut.FindAll("[role=tabpanel]:not([hidden])")).GetAttribute("data-settings-panel"));
    }

    [Fact]
    public async Task Tabs_and_panels_are_wired_with_roving_tabindex_and_the_channel_count()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true, baseUri: "/settings#chat");
        channels.Items =
        [
            new("ann", "Ann", null, true, false, ChannelRuntimeState.Watching, true, "EventSub connected"),
            new("bob", "Bob", null, true, false, ChannelRuntimeState.Watching, true, "EventSub connected"),
        ];

        IRenderedComponent<Settings> cut = context.Render<Settings>();

        Assert.Equal("tablist", cut.Find("[data-settings-tabs]").GetAttribute("role"));
        foreach (var tab in cut.FindAll("[role=tab]"))
        {
            var panel = cut.Find($"#{tab.GetAttribute("aria-controls")}");
            Assert.Equal("tabpanel", panel.GetAttribute("role"));
            Assert.Equal(tab.Id, panel.GetAttribute("aria-labelledby"));
            Assert.Equal(tab.GetAttribute("aria-selected") == "true" ? "0" : "-1", tab.GetAttribute("tabindex"));
        }
        Assert.Equal("2", cut.Find("[data-settings-tab=channels] [data-settings-tab-count]").TextContent.Trim());
    }

    [Fact]
    public async Task Clicking_a_tab_replaces_the_fragment_and_never_adds_a_history_entry()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        IRenderedComponent<Settings> cut = context.Render<Settings>();

        cut.Find("[data-settings-tab=chat]").Click();

        Assert.EndsWith("/settings#chat", navigation.Uri);
        var history = ((Bunit.TestDoubles.BunitNavigationManager)navigation).History;
        Assert.True(history.First().Options.ReplaceHistoryEntry);
        Assert.EndsWith("/settings#chat", history.First().Uri);
        Assert.Equal("chat", Assert.Single(cut.FindAll("[role=tabpanel]:not([hidden])")).GetAttribute("data-settings-panel"));
    }

    [Fact]
    public async Task A_location_change_to_a_fragment_selects_that_tab()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        IRenderedComponent<Settings> cut = context.Render<Settings>();

        await cut.InvokeAsync(() => navigation.NavigateTo("/settings#twitch"));

        Assert.Equal("account", Assert.Single(cut.FindAll("[role=tabpanel]:not([hidden])")).GetAttribute("data-settings-panel"));
    }

    [Theory]
    [InlineData("channels", "ArrowRight", "chat")]
    [InlineData("account", "ArrowRight", "channels")]
    [InlineData("channels", "ArrowLeft", "account")]
    [InlineData("chat", "ArrowLeft", "channels")]
    public async Task Arrow_keys_move_between_tabs_and_wrap(string from, string key, string to)
    {
        await using BunitContext context = CreateContext(out _, signedIn: true, baseUri: $"/settings#{from}");
        IRenderedComponent<Settings> cut = context.Render<Settings>();

        cut.Find($"[data-settings-tab={from}]").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = key });

        Assert.Equal(to, Assert.Single(cut.FindAll("[role=tab][aria-selected=true]")).GetAttribute("data-settings-tab"));
    }

    [Fact]
    public async Task Signed_out_shows_no_tabs_and_the_chat_panel_after_the_connect_prompt()
    {
        await using BunitContext context = CreateContext(out _, signedIn: false);

        IRenderedComponent<Settings> cut = context.Render<Settings>();

        Assert.Empty(cut.FindAll("[role=tablist]"));
        Assert.Empty(cut.FindAll("[role=tabpanel]"));
        Assert.Single(cut.FindAll("[data-chat-settings]"));
    }

    [Fact]
    public async Task The_page_says_changes_save_automatically()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);

        IRenderedComponent<Settings> cut = context.Render<Settings>();

        Assert.Equal("Changes save automatically.", cut.Find("[data-settings-autosave]").TextContent.Trim());
    }

    [Fact]
    public async Task The_https_note_moves_to_the_account_tab_when_signed_in()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true, baseUri: "http://example.test/settings#account");

        IRenderedComponent<Settings> cut = context.Render<Settings>();

        Assert.Single(cut.FindAll("[data-settings-panel=account] [data-https-note]"));
        Assert.Single(cut.FindAll("[data-https-note]"));
    }

    [Fact]
    public async Task Connection_status_replaces_push_status_and_each_badge_is_per_channel()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items =
        [
            new("ann", "Ann", null, true, false, ChannelRuntimeState.Watching, true, "EventSub connected"),
            new("bob", "Bob", null, true, false, ChannelRuntimeState.Watching, false, "User ID not resolved yet"),
        ];

        // Connection status is a sibling section of Channels (#179 review), so render both.
        IRenderedComponent<SettingsSections> cut = context.Render<SettingsSections>();

        Assert.Equal("Connection status", cut.Find("[data-connection-status] h2").TextContent);
        Assert.Empty(cut.FindAll("[data-push-status]"));
        Assert.Equal("ann", cut.Find("[data-push='connected']").Closest("[data-channel]")!.GetAttribute("data-channel"));
        Assert.Equal("bob", cut.Find("[data-push='polling']").Closest("[data-channel]")!.GetAttribute("data-channel"));
        Assert.Contains("User ID not resolved yet", cut.Find("[data-push='polling']").GetAttribute("title"));
    }

    [Fact]
    public async Task Stop_confirms_finalization_then_offers_resume()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items = [new("ann", "Ann", null, true, false, ChannelRuntimeState.Recording, true, "EventSub connected")];
        var pending = new TaskCompletionSource();
        channels.OnStop = _ => pending.Task;
        var dialogs = context.Render<MudBlazor.MudDialogProvider>();
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        cut.Find("[data-channel='ann'] [data-channel-stop]").Click();

        Assert.True(dialogs.HasOpenDialog("Stop recording for Ann?"));
        Assert.Contains("finalized", dialogs.Find("[data-channel-stop-dialog]").TextContent);
        Assert.Contains("stays paused", dialogs.Find("[data-channel-stop-dialog]").TextContent);
        Assert.Empty(channels.Calls);

        dialogs.Find("[data-channel-stop-confirm]").Click();

        // Click returns before the handler runs when another render holds the dispatcher.
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(["stop:ann"], channels.Calls);
            Assert.Equal("Stopping…", cut.Find("[data-channel='ann'] [data-channel-busy]").TextContent);
        });
        Assert.Equal("status", cut.Find("[data-channel='ann'] [data-channel-busy]").GetAttribute("role"));

        channels.Items = [new("ann", "Ann", null, true, true, ChannelRuntimeState.Paused, true, "EventSub connected")];
        await cut.InvokeAsync(pending.SetResult);

        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-channel='ann'] [data-channel-resume]")));
        Assert.Equal("Channel paused", context.Services.GetRequiredService<MudBlazor.ISnackbar>().CurrentMessage());
    }

    [Fact]
    public async Task Resume_is_immediate_and_restores_the_stop_action()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items = [new("ann", "Ann", null, true, true, ChannelRuntimeState.Paused, true, "EventSub connected")];
        var pending = new TaskCompletionSource();
        channels.OnResume = _ => pending.Task;
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        cut.Find("[data-channel='ann'] [data-channel-resume]").Click();

        Assert.Equal(["resume:ann"], channels.Calls);
        Assert.Equal("Resuming…", cut.Find("[data-channel='ann'] [data-channel-busy]").TextContent);
        Assert.Equal("status", cut.Find("[data-channel='ann'] [data-channel-busy]").GetAttribute("role"));

        channels.Items = [new("ann", "Ann", null, true, false, ChannelRuntimeState.Watching, true, "EventSub connected")];
        await cut.InvokeAsync(pending.SetResult);

        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-channel='ann'] [data-channel-stop]")));
        Assert.Equal("Recording resumed", context.Services.GetRequiredService<MudBlazor.ISnackbar>().CurrentMessage());
    }

    [Theory]
    [InlineData("http://media.lan/settings", true)]
    [InlineData("http://localhost:8080/settings", false)]
    [InlineData("http://127.0.0.1/settings", false)]
    [InlineData("https://media.example/settings", false)]
    public async Task The_https_note_shows_only_on_plain_http_outside_localhost(string uri, bool shown)
    {
        await using BunitContext context = CreateContext(out _, signedIn: false, baseUri: uri);

        IRenderedComponent<Settings> cut = context.Render<Settings>();

        Assert.Equal(shown, cut.FindAll("[data-https-note]").Count == 1);
    }

    [Fact]
    public async Task The_add_field_comes_before_the_channel_list()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items = [new("ann", "Ann", null, true, false, ChannelRuntimeState.Watching, true, "EventSub connected")];
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        string markup = cut.Markup;
        int add = markup.IndexOf("data-channel-add", StringComparison.Ordinal);
        int list = markup.IndexOf("data-channel-list", StringComparison.Ordinal);

        Assert.InRange(add, 0, list - 1);
    }

    [Fact]
    public async Task Add_field_asks_for_a_twitch_channel()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        Assert.Equal("Add a Twitch channel", cut.Find("[data-channel-login]").GetAttribute("placeholder"));
    }

    [Fact]
    public async Task Add_trims_and_lowercases_shows_busy_then_clears_and_announces()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        var pending = new TaskCompletionSource();
        channels.OnAdd = _ => pending.Task;
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        Assert.True(cut.Find("[data-channel-add]").HasAttribute("disabled"));
        cut.Find("[data-channel-login]").Input("  Mock_Wren ");
        cut.Find("[data-channel-add]").Click();

        Assert.Equal(["add:mock_wren"], channels.Calls);
        Assert.Equal("true", cut.Find("[data-channel-add]").GetAttribute("aria-busy"));
        Assert.True(cut.Find("[data-channel-add]").HasAttribute("disabled"));

        await cut.InvokeAsync(pending.SetResult);

        cut.WaitForAssertion(() => Assert.Equal("", cut.Find("[data-channel-login]").GetAttribute("value")));
        Assert.Null(cut.Find("[data-channel-add]").GetAttribute("aria-busy"));
        Assert.Equal("Channel added", context.Services.GetRequiredService<MudBlazor.ISnackbar>().CurrentMessage());
    }

    [Theory]
    [InlineData("unknown", "No Twitch channel is named “mock_wren”.")]
    [InlineData("invalid", "That is not a valid Twitch login.")]
    [InlineData("duplicate", "Channel 'mock_wren' is already watched.")]
    [InlineData("unexpected", "Could not reach Twitch. Try again.")]
    [InlineData("network", "Could not reach Twitch. Try again.")]
    [InlineData("session", "Your Twitch session ended. Reconnect to manage channels.")]
    public async Task Add_failures_show_an_inline_error_and_keep_the_input(string failure, string message)
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.OnAdd = login => Task.FromException(failure switch
        {
            "unknown" => new UnknownChannelException(login),
            "invalid" => new ArgumentException("bad"),
            "duplicate" => new InvalidOperationException($"Channel '{login}' is already watched."),
            "unexpected" => new FormatException("odd"),
            "network" => new HttpRequestException("down"),
            _ => new UnauthorizedAccessException(),
        });
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        cut.Find("[data-channel-login]").Input("mock_wren");
        cut.Find("[data-channel-login]").KeyDown("Enter");

        cut.WaitForAssertion(() => Assert.Equal(message, cut.Find("[data-channel-add-error]").TextContent));
        Assert.Equal("alert", cut.Find("[data-channel-add-error]").GetAttribute("role"));
        Assert.Equal("true", cut.Find("[data-channel-login]").GetAttribute("aria-invalid"));
        Assert.Equal("mock_wren", cut.Find("[data-channel-login]").GetAttribute("value"));
    }

    [Fact]
    public async Task Remove_confirms_that_recordings_are_kept_then_shows_removing_until_done()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items = [new("ann", "Ann", null, true, false, ChannelRuntimeState.Recording, true, "EventSub connected")];
        var pending = new TaskCompletionSource();
        channels.OnRemove = _ => pending.Task;
        var dialogs = context.Render<MudBlazor.MudDialogProvider>();
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        cut.Find("[data-channel-remove]").Click();
        Assert.True(dialogs.HasOpenDialog("Remove Ann?"));
        Assert.Contains("Recordings are kept.", dialogs.Find("[data-channel-remove-dialog]").TextContent);
        Assert.Empty(channels.Calls);

        dialogs.Find("[data-channel-remove-confirm]").Click();

        // Click returns before the handler runs when another render holds the dispatcher.
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(["remove:ann"], channels.Calls);
            Assert.Equal("Removing…", cut.Find("[data-channel='ann'] [data-channel-busy]").TextContent);
        });
        dialogs.WaitForAssertion(() => Assert.False(dialogs.HasOpenDialog("Remove Ann?")));
        Assert.Equal("status", cut.Find("[data-channel='ann'] [data-channel-busy]").GetAttribute("role"));
        Assert.Empty(cut.FindAll("[data-channel='ann'] [data-channel-remove]"));

        channels.Items = [];
        await cut.InvokeAsync(pending.SetResult);

        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-channels-empty]")));
        Assert.Equal("Channel removed", context.Services.GetRequiredService<MudBlazor.ISnackbar>().CurrentMessage());
    }

    [Fact]
    public async Task A_channel_row_offers_Keep_all_and_keeping_applies_at_once()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items = [Ann];
        var dialogs = context.Render<MudBlazor.MudDialogProvider>();
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        Assert.Empty(cut.FindAll("[data-channel='ann'] [data-kept-badge]"));
        Assert.Equal("Keep all", cut.Find("[data-channel-keep]").TextContent.Trim());
        cut.Find("[data-channel-keep]").Click();

        cut.WaitForAssertion(() => Assert.Equal(["kept:ann:True"], channels.Calls));
        Assert.False(dialogs.HasOpenDialog("Stop keeping all of Ann's recordings?"));
    }

    [Fact]
    public async Task A_kept_channel_shows_the_badge_and_un_keeping_with_nothing_to_expire_applies_at_once()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items = [Ann with { Kept = true }];
        channels.OnCountExpiredIfUnkept = _ => 0;
        var dialogs = context.Render<MudBlazor.MudDialogProvider>();
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        Assert.Equal("Kept", cut.Find("[data-channel='ann'] [data-kept-badge]").TextContent.Trim());
        Assert.Equal("Stop keeping all", cut.Find("[data-channel-keep]").TextContent.Trim());
        Assert.Equal("true", cut.Find("[data-channel-keep]").GetAttribute("aria-pressed"));
        cut.Find("[data-channel-keep]").Click();

        cut.WaitForAssertion(() => Assert.Equal(["kept:ann:False"], channels.Calls));
        Assert.False(dialogs.HasOpenDialog("Stop keeping all of Ann's recordings?"));
    }

    [Fact]
    public async Task Un_keeping_a_channel_that_would_expire_recordings_confirms_with_the_count_first()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items = [Ann with { Kept = true }];
        channels.OnCountExpiredIfUnkept = _ => 3;
        var dialogs = context.Render<MudBlazor.MudDialogProvider>();
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        cut.Find("[data-channel-keep]").Click();

        Assert.True(dialogs.HasOpenDialog("Stop keeping all of Ann's recordings?"));
        Assert.Contains(
            "3 recordings are older than the retention period and will be deleted soon.",
            dialogs.Find("[data-channel-unkeep-body]").TextContent);
        Assert.Empty(channels.Calls);

        dialogs.Find("[data-channel-unkeep-confirm]").Click();

        cut.WaitForAssertion(() => Assert.Equal(["kept:ann:False"], channels.Calls));
    }

    [Fact]
    public async Task Cancelling_the_un_keep_confirmation_changes_nothing()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items = [Ann with { Kept = true }];
        channels.OnCountExpiredIfUnkept = _ => 1;
        var dialogs = context.Render<MudBlazor.MudDialogProvider>();
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        cut.Find("[data-channel-keep]").Click();
        Assert.Contains("1 recording is older", dialogs.Find("[data-channel-unkeep-body]").TextContent);
        dialogs.Find("[data-channel-unkeep-cancel]").Click();

        dialogs.WaitForAssertion(() => Assert.False(dialogs.HasOpenDialog("Stop keeping all of Ann's recordings?")));
        Assert.Empty(channels.Calls);
    }

    private static readonly ChannelView Ann =
        new("ann", "Ann", null, true, false, ChannelRuntimeState.Watching, true, "EventSub connected");

    [Fact]
    public async Task Remove_offers_an_unchecked_delete_choice_naming_the_recordings_and_keeps_them_by_default()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items = [Ann];
        channels.OnStats = _ => new ChannelRecordingStats(14, 38L * 1024 * 1024 * 1024, 2, false, false);
        var dialogs = context.Render<MudBlazor.MudDialogProvider>();
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        cut.Find("[data-channel-remove]").Click();

        string dialog = dialogs.Find("[data-channel-remove-dialog]").TextContent;
        Assert.Contains("Also permanently delete 14 recordings (", dialog);
        Assert.Contains(", including 2 kept", dialog);
        Assert.Contains("Recordings are kept.", dialog);
        Assert.False(dialogs.Find("input[data-channel-remove-delete]").HasAttribute("checked"));
        Assert.Equal("Remove", dialogs.Find("[data-channel-remove-confirm]").TextContent.Trim());

        dialogs.Find("[data-channel-remove-confirm]").Click();

        cut.WaitForAssertion(() => Assert.Equal(["remove:ann"], channels.Calls));
        Assert.Equal("Channel removed", context.Services.GetRequiredService<MudBlazor.ISnackbar>().CurrentMessage());
    }

    [Fact]
    public async Task Checking_the_delete_choice_warns_relabels_confirm_and_reports_the_deleted_count()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items = [Ann];
        channels.OnStats = _ => new ChannelRecordingStats(3, 1024, 0, false, false);
        channels.OnRemoveAndDelete = (_, _) => Task.FromResult(new ChannelRemovalResult(3, 0));
        var dialogs = context.Render<MudBlazor.MudDialogProvider>();
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        cut.Find("[data-channel-remove]").Click();
        dialogs.Find("input[data-channel-remove-delete]").Change(true);

        Assert.Contains("permanently deleted", dialogs.Find("[data-channel-remove-body]").TextContent);
        Assert.DoesNotContain("Recordings are kept.", dialogs.Find("[data-channel-remove-dialog]").TextContent);
        Assert.Equal("Remove and delete", dialogs.Find("[data-channel-remove-confirm]").TextContent.Trim());

        dialogs.Find("[data-channel-remove-confirm]").Click();

        cut.WaitForAssertion(() => Assert.Equal(["remove:ann:delete=True"], channels.Calls));
        Assert.Equal(
            "Channel removed. 3 recordings deleted.",
            context.Services.GetRequiredService<MudBlazor.ISnackbar>().CurrentMessage());
    }

    [Fact]
    public async Task A_channel_without_recordings_has_no_delete_choice_and_nothing_to_keep()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items = [Ann];
        channels.OnStats = _ => new ChannelRecordingStats(0, 0, 0, false, false);
        var dialogs = context.Render<MudBlazor.MudDialogProvider>();
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        cut.Find("[data-channel-remove]").Click();

        Assert.Empty(dialogs.FindAll("[data-channel-remove-delete]"));
        Assert.DoesNotContain("Recordings are kept.", dialogs.Find("[data-channel-remove-dialog]").TextContent);
    }

    [Fact]
    public async Task Unavailable_recording_stats_hide_the_delete_choice_and_keep_the_old_wording()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items = [Ann];
        channels.OnStats = _ => throw new InvalidOperationException("library");
        var dialogs = context.Render<MudBlazor.MudDialogProvider>();
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        cut.Find("[data-channel-remove]").Click();

        Assert.Empty(dialogs.FindAll("[data-channel-remove-delete]"));
        Assert.Contains("Recordings are kept.", dialogs.Find("[data-channel-remove-dialog]").TextContent);
    }

    [Fact]
    public void The_delete_label_and_result_message_cover_every_size_and_failure_case()
    {
        Assert.Equal(
            "Also permanently delete 1 recording (1.0 KB)",
            ChannelSettings.RemoveCheckboxLabel(new(1, 1024, 0, false, false)));
        Assert.Contains("plus the live capture",
            ChannelSettings.RemoveCheckboxLabel(new(2, 1024, 0, true, false)));
        Assert.Contains("(about ",
            ChannelSettings.RemoveCheckboxLabel(new(2, 1024, 0, false, true)));
        Assert.EndsWith(", including 2 kept",
            ChannelSettings.RemoveCheckboxLabel(new(5, 1024, 2, false, false)));

        Assert.Equal("Channel removed. 1 recording deleted.",
            ChannelSettings.RemovedMessage(new(1, 0)));
        Assert.Equal("Channel removed. 12 of 14 recordings deleted; 2 couldn't be deleted.",
            ChannelSettings.RemovedMessage(new(12, 2)));
    }

    [Fact]
    public async Task A_failed_remove_restores_the_row_with_an_error()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items = [new("ann", "Ann", null, true, false, ChannelRuntimeState.Watching, true, "EventSub connected")];
        channels.OnRemove = _ => Task.FromException(new IOException("disk"));
        var dialogs = context.Render<MudBlazor.MudDialogProvider>();
        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        cut.Find("[data-channel-remove]").Click();
        dialogs.Find("[data-channel-remove-confirm]").Click();

        cut.WaitForAssertion(() =>
            Assert.Equal("Could not remove Ann. Try again.", cut.Find("[data-channel='ann'] [role='alert']").TextContent));
        Assert.NotNull(cut.Find("[data-channel='ann'] [data-channel-remove]"));
    }

    [Fact]
    public async Task The_header_puts_an_exit_button_before_the_heading()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);

        IRenderedComponent<Settings> cut = context.Render<Settings>();

        AngleSharp.Dom.IElement exit = ExitButton(cut);
        AngleSharp.Dom.IElement heading = cut.Find("h1");
        Assert.Equal("Settings", heading.TextContent.Trim());
        Assert.Equal("Escape", exit.GetAttribute("aria-keyshortcuts"));
        // Document order: the exit comes first, then the heading.
        Assert.Equal(
            [exit, heading],
            cut.FindAll("button[aria-label='Exit settings'], h1"));
    }

    [Fact]
    public async Task Exit_goes_home_after_a_direct_visit()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        var navigation = context.Services.GetRequiredService<NavigationManager>();

        IRenderedComponent<Settings> cut = context.Render<Settings>();
        ExitButton(cut).Click();

        Assert.Equal("http://localhost/", navigation.Uri);
        Assert.DoesNotContain(context.IslandCalls("settings-exit"), call => call.Verb == "back");
    }

    [Fact]
    public async Task Exit_goes_back_to_the_previous_page_in_history()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        var navigation = context.Services.GetRequiredService<NavigationManager>();

        IRenderedComponent<CascadingValue<NavigationHistory>> cut = RenderWithHistory(context);
        ExitButton(cut).Click();

        Assert.Contains(context.IslandCalls("settings-exit"), call => call.Verb == "back");
        Assert.Equal("http://localhost/settings", navigation.Uri);
    }

    [Fact]
    public async Task Exit_goes_back_only_once_when_pressed_twice()
    {
        // A double click (or Esc and the button together) must not skip a page of history.
        await using BunitContext context = CreateContext(out _, signedIn: true);

        IRenderedComponent<CascadingValue<NavigationHistory>> cut = RenderWithHistory(context);
        ExitButton(cut).Click();
        await cut.InvokeAsync(() => cut.FindComponent<SettingsExit>().Instance.ExitAsync());

        Assert.Single(context.IslandCalls("settings-exit"), call => call.Verb == "back");
    }

    [Fact]
    public async Task The_exit_island_boots_esc_and_marks_the_button_ready()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);

        IRenderedComponent<Settings> cut = context.Render<Settings>();

        IslandCall boot = Assert.Single(context.IslandCalls("settings-exit"), call => call.Verb == "boot");
        Assert.IsType<DotNetObjectReference<SettingsExit>>(boot.Arguments[0]);
        cut.WaitForAssertion(() => Assert.True(ExitButton(cut).HasAttribute("data-sk-ready")));
    }

    [Fact]
    public async Task Exit_navigates_when_the_island_never_booted()
    {
        // A boot that fails leaves nothing in the browser to take the viewer back, so the button and
        // Esc would silently do nothing; the fallback keeps the page's only way out working.
        await using var context = new BunitContext();
        context.Services.AddLogging();
        context.Services.AddStreamKeeprMudServices();
        // Registered last, so the island calls never reach a browser.
        context.Services.AddSingleton<IJSRuntime>(new UnreachableIslands());
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/settings");
        var history = new NavigationHistory("http://localhost/r/abc");
        history.Visit(navigation.Uri);

        IRenderedComponent<CascadingValue<NavigationHistory>> cut = context.Render<CascadingValue<NavigationHistory>>(
            parameters => parameters
                .Add(value => value.Value, history)
                .Add(value => value.IsFixed, true)
                .AddChildContent<SettingsExit>());
        Assert.False(ExitButton(cut).HasAttribute("data-sk-ready"), "the boot did not fail");

        ExitButton(cut).Click();

        Assert.Equal("http://localhost/", navigation.Uri);
    }

    /// <summary>A browser whose island registry never answers, as after a failed boot.</summary>
    private sealed class UnreachableIslands : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            throw new JSException("the island registry is not there");

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken,
            object?[]? args) => throw new JSException("the island registry is not there");
    }

    [Fact]
    public async Task Leaving_the_page_releases_esc()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        context.Render<Settings>();

        await context.DisposeComponentsAsync();

        Assert.Contains(context.IslandCalls("settings-exit"), call => call.Verb == "dispose");
    }

    [Fact]
    public async Task Connection_status_is_its_own_section_after_channels()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);

        IRenderedComponent<ChannelSettings> channels = context.Render<ChannelSettings>();
        IRenderedComponent<SettingsSections> sections = context.Render<SettingsSections>();

        // Channels and Connection status are separate components, placed independently.
        Assert.Empty(channels.FindAll("[data-connection-status]"));
        Assert.NotNull(sections.Find("[data-connection-status]"));
    }

    [Fact]
    public async Task A_capturing_channel_shows_the_rec_badge_on_its_avatar()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items =
        [
            new("ann", "Ann", null, true, false, ChannelRuntimeState.Recording, true, "EventSub connected"),
            new("bob", "Bob", null, true, false, ChannelRuntimeState.Watching, true, "EventSub connected"),
        ];

        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        Assert.NotNull(cut.Find("[data-channel='ann'] [data-live-ring]"));
        Assert.Empty(cut.FindAll("[data-channel='bob'] [data-live-ring]"));
    }

    [Fact]
    public async Task Signed_in_the_page_shows_account_connection_and_about_sections_beside_the_tabs()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);

        IRenderedComponent<Settings> cut = context.Render<Settings>();

        // The page renders the shared sections.
        Assert.NotNull(cut.FindComponent<SettingsSections>());
        Assert.Equal(
            ["Twitch account", "Connection status", "About"],
            cut.FindAll("section[aria-labelledby]")
                .Select(section => cut.Find($"#{section.GetAttribute("aria-labelledby")}").TextContent.Trim()));
    }

    [Fact]
    public async Task About_links_open_the_configured_project_and_twitch_in_a_new_tab()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);

        IRenderedComponent<Settings> cut = context.Render<Settings>();

        var github = cut.Find("#about a[aria-label='StreamKeepr on GitHub (opens in a new tab)']");
        Assert.Equal("https://github.com/example/streamkeepr", github.GetAttribute("href"));
        Assert.Equal("_blank", github.GetAttribute("target"));
        Assert.Contains("noopener", github.GetAttribute("rel"));

        var twitch = cut.Find("#about a[aria-label='Twitch (opens in a new tab)']");
        Assert.Equal("https://twitch.example/", twitch.GetAttribute("href"));
        Assert.Equal("_blank", twitch.GetAttribute("target"));
        Assert.Contains("noopener", twitch.GetAttribute("rel"));
        Assert.EndsWith("twitch-glitch.svg", twitch.QuerySelector("[data-twitch-mark]")!.GetAttribute("src"));
    }

    [Fact]
    public async Task The_account_avatar_takes_the_login_channel_colour()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);

        IRenderedComponent<SettingsSections> cut = context.Render<SettingsSections>();

        Assert.Equal(
            ChannelColor.For("mock_admin").ToString(System.Globalization.CultureInfo.InvariantCulture),
            cut.Find("[data-settings-account] [data-channel-color]").GetAttribute("data-channel-color"));
        Assert.Equal("Signed in", cut.Find("[data-settings-account] [data-account-connected]").TextContent.Trim());
    }

    [Fact]
    public async Task Channel_rows_are_a_list_and_the_add_field_is_labelled()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items =
        [
            new("ann", "Ann", null, true, false, ChannelRuntimeState.Watching, true, "EventSub connected"),
            new("bob", "Bob", null, true, false, ChannelRuntimeState.Watching, false, "User ID not resolved yet"),
        ];

        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        Assert.Equal("list", cut.Find("[data-channel-list]").GetAttribute("role"));
        Assert.All(cut.FindAll("[data-channel]"), row => Assert.Equal("listitem", row.GetAttribute("role")));
        string id = cut.Find("[data-channel-login]").GetAttribute("id")!;
        Assert.Equal("Add channel", cut.Find($"label[for='{id}']").TextContent.Trim());
        Assert.Equal("false", cut.Find("[data-channel-login]").GetAttribute("spellcheck"));
    }

    [Fact]
    public async Task Push_is_healthy_and_polling_is_amber_with_a_schedule_icon()
    {
        await using BunitContext context = CreateContext(out TestChannelsView channels, signedIn: true);
        channels.Items =
        [
            new("ann", "Ann", null, true, false, ChannelRuntimeState.Watching, true, "EventSub connected"),
            new("bob", "Bob", null, true, false, ChannelRuntimeState.Watching, false, "User ID not resolved yet"),
        ];

        IRenderedComponent<ChannelSettings> cut = context.Render<ChannelSettings>();

        Assert.Equal("Realtime", cut.Find("[data-push='connected']").TextContent.Trim());
        Assert.Equal("Polling", cut.Find("[data-push='polling']").TextContent.Trim());
        Assert.Equal("healthy", cut.Find("[data-push='connected']").GetAttribute("data-status"));
        Assert.Equal("partial", cut.Find("[data-push='polling']").GetAttribute("data-status"));
        Assert.Equal("schedule", cut.Find("[data-push='polling']").GetAttribute("data-status-icon"));
    }

    private const string AccountImage = "https://static-cdn.jtvnw.net/jtv_user_pictures/mock-profile.png";

    private static IRenderedComponent<CascadingValue<NavigationHistory>> RenderWithHistory(BunitContext context)
    {
        var history = new NavigationHistory("http://localhost/r/abc");
        history.Visit(context.Services.GetRequiredService<NavigationManager>().Uri);
        return context.Render<CascadingValue<NavigationHistory>>(parameters => parameters
            .Add(value => value.Value, history)
            .Add(value => value.IsFixed, true)
            .AddChildContent<Settings>());
    }

    private static AngleSharp.Dom.IElement ExitButton<TComponent>(IRenderedComponent<TComponent> cut)
        where TComponent : IComponent =>
        cut.Find("button[aria-label='Exit settings']");

    private static BunitContext CreateContext(
        out TestChannelsView channels, bool signedIn, string? baseUri = null, string accountImage = AccountImage,
        bool isPrivate = false)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddStreamKeeprMudServices();
        context.Services.AddLogging();
        if (isPrivate)
        {
            // ADR-0013: a non-empty allowlist makes the app private.
            context.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(
                new StreamKeepr.Configuration.AuthOptions { AllowedTwitchLogins = ["mock_admin"] }));
        }
        context.Services.AddSingleton(new AdminSessionState());
        context.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<StreamKeepr.Configuration.LinksOptions>>(
            Microsoft.Extensions.Options.Options.Create(new StreamKeepr.Configuration.LinksOptions
            {
                GitHub = "https://github.com/example/streamkeepr",
                Twitch = "https://twitch.example/",
            }));
        context.Services.AddSingleton<AntiforgeryStateProvider>(new FixedAntiforgery());
        channels = new TestChannelsView();
        context.Services.AddSingleton<IChannelsView>(channels);
        context.Services.AddSingleton<StreamKeepr.Infrastructure.Emotes.IEmoteProviderSettings>(
            new StreamKeepr.Tests.Emotes.FakeEmoteProviderSettings());
        context.Services.AddScoped<IEmoteSettingsView, EmoteSettingsView>();
        context.Services.AddSingleton<IRetentionSettingsView>(new StreamKeepr.Tests.Retention.FakeRetentionSettingsView());
        context.Services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        // Settings › Chat reads the viewer's chat sync offset.
        context.Services.AddSingleton<IClientStateStore>(new TestClientStateStore());
        context.Services.AddScoped<UiPreferences>();
        context.Services.AddScoped<ViewerPanelState>();
        context.Services.AddSingleton<IConnectionStatusView>(new TestConnectionStatusView
        {
            Status = new ConnectionStatus(
                "WebSocket", EventSubConnection.Connected, 2, 2,
                Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy, "2 channels watched.",
                DateTimeOffset.UnixEpoch, null, DateTimeOffset.UnixEpoch, null, null, null,
                TimeSpan.FromSeconds(30)),
        });

        BunitAuthorizationContext auth = context.AddAuthorization();
        if (signedIn)
            auth.SetAuthorized("mock_admin").SetClaims(
                new Claim(AdminAuth.DisplayNameClaim, "Mock Admin"),
                new Claim(AdminAuth.ProfileImageClaim, accountImage));
        else
            auth.SetNotAuthorized();

        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(baseUri ?? "/settings");
        return context;
    }

    private sealed class FixedAntiforgery : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken? GetAntiforgeryToken() =>
            new("test-token", "__RequestVerificationToken");
    }
}
