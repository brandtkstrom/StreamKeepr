using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using StreamKeepr.Components.Features.Settings;
using StreamKeepr.Tests.Retention;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

public sealed class RecordingsSettingsTests
{
    private static BunitContext CreateContext(FakeRetentionSettingsView view, bool admin)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddStreamKeeprMudServices();
        context.Services.AddLogging();
        context.Services.AddSingleton<IRetentionSettingsView>(view);
        BunitAuthorizationContext auth = context.AddAuthorization();
        if (admin)
            auth.SetAuthorized("mock_admin");
        else
            auth.SetNotAuthorized();
        return context;
    }

    // The confirmation is a MudDialog, which renders inside its provider rather than the component.
    private static IRenderedComponent<RecordingsSettings> Render(
        BunitContext context, out IRenderedComponent<MudBlazor.MudDialogProvider> dialogs)
    {
        context.Render<MudBlazor.MudPopoverProvider>();
        dialogs = context.Render<MudBlazor.MudDialogProvider>();
        return context.Render<RecordingsSettings>();
    }

    private static IRenderedComponent<RecordingsSettings> Render(BunitContext context) =>
        Render(context, out _);

    [Theory]
    [InlineData(null, "Off. Recordings are kept until an admin deletes them.")]
    [InlineData(5, "Recordings are deleted 5 days after they end, unless you keep them first. Open recordings are never deleted.")]
    [InlineData(1, "Recordings are deleted 1 day after they end, unless you keep them first. Open recordings are never deleted.")]
    public async Task Viewers_see_the_current_value_read_only(int? days, string expected)
    {
        await using BunitContext context = CreateContext(new FakeRetentionSettingsView { Days = days }, admin: false);

        IRenderedComponent<RecordingsSettings> cut = Render(context);

        Assert.Equal(expected, cut.Find("[data-retention-value]").TextContent.Trim());
        Assert.Empty(cut.FindAll("input"));
        Assert.Empty(cut.FindAll("[data-retention-save]"));
        Assert.Contains("Sign in to change", cut.Find("[data-retention-signin]").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Switching_it_on_prefills_five_days_and_saves_at_once_when_nothing_would_be_deleted()
    {
        var view = new FakeRetentionSettingsView { Days = null, Expired = 0 };
        await using BunitContext context = CreateContext(view, admin: true);
        IRenderedComponent<RecordingsSettings> cut = Render(context);
        Assert.Empty(cut.FindAll("[data-retention-days]"));
        Assert.True(cut.Find("[data-retention-save]").HasAttribute("disabled"));

        cut.Find("[data-retention-toggle]").Change(true);

        Assert.Equal("5", cut.Find("[data-retention-days]").GetAttribute("value"));
        cut.Find("[data-retention-save]").Click();

        Assert.Equal([5], view.Saved);
    }

    [Fact]
    public async Task A_change_that_would_delete_recordings_asks_first_with_the_count()
    {
        var view = new FakeRetentionSettingsView { Days = null, Expired = 12 };
        await using BunitContext context = CreateContext(view, admin: true);
        IRenderedComponent<RecordingsSettings> cut = Render(context, out var dialogs);
        cut.Find("[data-retention-toggle]").Change(true);

        cut.Find("[data-retention-save]").Click();

        Assert.Empty(view.Saved);
        Assert.Contains(
            "12 recordings will be deleted at the next cleanup",
            dialogs.Find("[data-retention-confirm-text]").TextContent,
            StringComparison.Ordinal);

        dialogs.Find("[data-retention-confirm]").Click();

        Assert.Equal([5], view.Saved);
        Assert.Empty(dialogs.FindAll("[data-retention-confirm-text]"));
    }

    [Fact]
    public async Task Cancelling_the_confirmation_saves_nothing()
    {
        var view = new FakeRetentionSettingsView { Days = 30, Expired = 1 };
        await using BunitContext context = CreateContext(view, admin: true);
        IRenderedComponent<RecordingsSettings> cut = Render(context, out var dialogs);
        cut.Find("[data-retention-days]").Input("7");
        cut.Find("[data-retention-save]").Click();
        Assert.Contains("1 recording will be deleted", dialogs.Find("[data-retention-confirm-text]").TextContent, StringComparison.Ordinal);

        dialogs.Find("[data-retention-cancel]").Click();

        Assert.Empty(view.Saved);
        Assert.Equal(30, view.Days);
        Assert.Empty(dialogs.FindAll("[data-retention-confirm-text]"));
    }

    [Fact]
    public async Task Turning_it_off_never_asks()
    {
        var view = new FakeRetentionSettingsView { Days = 30, Expired = 9 };
        await using BunitContext context = CreateContext(view, admin: true);
        IRenderedComponent<RecordingsSettings> cut = Render(context);

        cut.Find("[data-retention-toggle]").Change(false);
        cut.Find("[data-retention-save]").Click();

        Assert.Equal([(int?)null], view.Saved);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("366")]
    [InlineData("-3")]
    [InlineData("2.5")]
    [InlineData("")]
    public async Task A_value_outside_one_to_365_is_rejected_with_a_clear_error_and_not_saved(string text)
    {
        var view = new FakeRetentionSettingsView { Days = 5 };
        await using BunitContext context = CreateContext(view, admin: true);
        IRenderedComponent<RecordingsSettings> cut = Render(context);

        cut.Find("[data-retention-days]").Input(text);
        cut.Find("[data-retention-save]").Click();

        Assert.Empty(view.Saved);
        Assert.Equal(
            "Enter a whole number of days from 1 to 365.",
            cut.Find("[data-retention-error]").TextContent.Trim());
        Assert.Equal("true", cut.Find("[data-retention-days]").GetAttribute("aria-invalid"));
    }
}
