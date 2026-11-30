using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using StreamKeepr.Components.Pages;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

/// <summary>Home at <c>/</c>: the Recording now and Recent recordings rows (#182).</summary>
public sealed class HomeRowsTests
{
    private const string HomeRowsModule = "./Components/Features/Home/HomeRows.razor.js";

    private static readonly DateTimeOffset Now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Open_sessions_fill_the_first_row_and_complete_sessions_the_second_newest_first()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out TestLibraryView view);
        Seed(view,
            Card("ann-live", "ann", RecordingState.Recording, hoursAgo: 3),
            Card("bob-back", "bob", RecordingState.Reconnecting, hoursAgo: 1),
            Card("ann-saved", "ann", RecordingState.Saved, hoursAgo: 5),
            Card("bob-partial", "bob", RecordingState.Partial, hoursAgo: 4));

        IRenderedComponent<Home> cut = context.Render<Home>();

        Assert.Equal(["bob-back", "ann-live"], CardIds(cut, "Recording now"));
        Assert.Equal(["bob-partial", "ann-saved"], CardIds(cut, "Recent recordings"));
        Assert.All(Cards(cut, "Recording now"), card => Assert.Equal("large", card.GetAttribute("data-card-size")));
        Assert.All(Cards(cut, "Recent recordings"), card => Assert.Equal("default", card.GetAttribute("data-card-size")));
        Assert.Equal("/r/bob-back?autoplay=1", Cards(cut, "Recording now")[0].GetAttribute("href"));
        Assert.Equal("2", cut.Find("[data-row-count]").TextContent.Trim());
        Assert.Equal("Recording, Bob B, reconnecting", RecordingCardTests.AccessibleName(Cards(cut, "Recording now")[0]));
    }

    [Fact]
    public async Task Recent_recordings_hold_the_twenty_newest_and_recording_now_is_never_truncated()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out TestLibraryView view);
        Seed(view,
        [
            .. Enumerable.Range(0, 25).Select(i => Card($"saved-{i:00}", "ann", RecordingState.Saved, hoursAgo: 10 + i)),
            .. Enumerable.Range(0, 22).Select(i => Card($"live-{i:00}", "bob", RecordingState.Recording, hoursAgo: i)),
        ]);

        IRenderedComponent<Home> cut = context.Render<Home>();

        Assert.Equal(22, CardIds(cut, "Recording now").Count);
        Assert.Equal(
            Enumerable.Range(0, 20).Select(i => $"saved-{i:00}"),
            CardIds(cut, "Recent recordings"));
    }

    [Fact]
    public async Task With_nothing_recording_the_first_row_keeps_its_heading_and_shows_one_note()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out TestLibraryView view);
        Seed(view, Card("ann-saved", "ann", RecordingState.Saved, hoursAgo: 5));

        IRenderedComponent<Home> cut = context.Render<Home>();

        Assert.NotNull(Heading(cut, "Recording now"));
        Assert.Empty(Cards(cut, "Recording now"));
        Assert.Equal("0", cut.Find("[data-row-count]").TextContent.Trim());
        Assert.StartsWith("Nothing is recording right now.", cut.Find("[data-nothing-recording]").TextContent.Trim());
        Assert.Equal(["ann-saved"], CardIds(cut, "Recent recordings"));
    }

    [Fact]
    public async Task While_the_library_loads_each_row_shows_three_skeleton_cards()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out TestLibraryView view);
        view.IsLoaded = false;
        Seed(view, Card("ann-saved", "ann", RecordingState.Saved, hoursAgo: 5));

        IRenderedComponent<Home> cut = context.Render<Home>();

        Assert.NotNull(Heading(cut, "Recording now"));
        Assert.NotNull(Heading(cut, "Recent recordings"));
        Assert.Equal(6, cut.FindAll("[data-card-skeleton]").Count);
        Assert.Empty(cut.FindAll("a[data-recording-id]"));
        Assert.Empty(cut.FindAll("[data-nothing-recording]"));
    }

    [Fact]
    public async Task A_session_moves_to_the_second_row_when_it_completes()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out TestLibraryView view);
        Seed(view, Card("ann-live", "ann", RecordingState.Recording, hoursAgo: 1));
        IRenderedComponent<Home> cut = context.Render<Home>();
        Assert.Equal(["ann-live"], CardIds(cut, "Recording now"));

        Seed(view, Card("ann-live", "ann", RecordingState.Saved, hoursAgo: 1));
        view.RaiseChanged();

        cut.WaitForAssertion(() =>
        {
            Assert.Empty(CardIds(cut, "Recording now"));
            Assert.Equal(["ann-live"], CardIds(cut, "Recent recordings"));
        });
    }

    [Fact]
    public async Task Show_all_opens_the_library_on_the_saved_filter()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out TestLibraryView view);
        Seed(view, Card("ann-saved", "ann", RecordingState.Saved, hoursAgo: 5));
        IRenderedComponent<Home> cut = context.Render<Home>();

        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Show all").Click();

        var navigation = context.Services.GetRequiredService<NavigationManager>();
        Assert.Equal("?state=saved", navigation.ToBaseRelativePath(navigation.Uri));
    }

    [Fact]
    public async Task Recent_recordings_has_mouse_only_chevrons_that_scroll_the_row_by_its_width()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out TestLibraryView view);
        BunitJSModuleInterop module = context.JSInterop.SetupModule(HomeRowsModule);
        module.SetupVoid("scrollRow", _ => true).SetVoidResult();
        Seed(view, Card("ann-saved", "ann", RecordingState.Saved, hoursAgo: 5));
        IRenderedComponent<Home> cut = context.Render<Home>();

        IReadOnlyList<IElement> chevrons = cut.FindAll("[data-row-scroll]");
        Assert.Equal(["-1", "1"], chevrons.Select(button => button.GetAttribute("data-row-scroll")));
        Assert.All(chevrons, button =>
        {
            Assert.Equal("BUTTON", button.TagName);
            Assert.Equal("true", button.GetAttribute("aria-hidden"));
            Assert.Equal("-1", button.GetAttribute("tabindex"));
        });

        chevrons[1].Click();
        chevrons[0].Click();

        IReadOnlyList<JSRuntimeInvocation> calls = module.Invocations["scrollRow"];
        Assert.Equal([1, -1], calls.Select(call => (int)call.Arguments[1]!));
        Assert.All(calls, call => Assert.IsType<ElementReference>(call.Arguments[0]));
    }

    [Fact]
    public async Task No_chevrons_while_the_library_loads()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out TestLibraryView view);
        view.IsLoaded = false;

        IRenderedComponent<Home> cut = context.Render<Home>();

        Assert.Empty(cut.FindAll("[data-row-scroll]"));
    }

    [Fact]
    public async Task An_empty_library_shows_no_rows()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out _);

        IRenderedComponent<Home> cut = context.Render<Home>();

        Assert.Empty(cut.FindAll("[data-home-rows]"));
    }

    [Fact]
    public async Task A_watch_page_shows_no_rows()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out TestLibraryView view);
        Seed(view, Card("ann-saved", "ann", RecordingState.Saved, hoursAgo: 5));

        IRenderedComponent<Home> cut = context.Render<Home>(p => p.Add(c => c.RecordingId, "r1"));

        Assert.Empty(cut.FindAll("[data-home-rows]"));
    }

    [Fact]
    public async Task Expiring_sessions_get_a_third_row_soonest_first_with_a_countdown_instead_of_the_date()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out TestLibraryView view);
        Seed(view,
            Card("ann-fresh", "ann", RecordingState.Saved, hoursAgo: 5),
            Expiring("ann-late", "ann", hoursUntil: 23),
            Expiring("bob-soon", "bob", hoursUntil: 5),
            Expiring("ann-over", "ann", hoursUntil: -2),
            Expiring("ann-far", "ann", hoursUntil: 25));

        IRenderedComponent<Home> cut = context.Render<Home>();

        Assert.Equal(["ann-over", "bob-soon", "ann-late"], CardIds(cut, "Expiring soon"));
        IReadOnlyList<string> headings = [.. cut.FindAll("h2").Select(heading => heading.TextContent.Trim())];
        Assert.Equal(["Recording now", "Recent recordings", "Expiring soon"], headings);
        string[] meta = [.. Cards(cut, "Expiring soon").Select(card => card.QuerySelector("[data-card-meta]")!.TextContent)];
        Assert.Equal(
            ["Ann A · Deleting soon", "Bob B · Expires in 5h", "Ann A · Expires in 23h"],
            meta);
        // The Recent row keeps the usual date meta.
        Assert.DoesNotContain("Expires", Cards(cut, "Recent recordings")[0].QuerySelector("[data-card-meta]")!.TextContent);
    }

    [Fact]
    public async Task With_nothing_expiring_there_is_no_row_and_no_heading()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out TestLibraryView view);
        Seed(view, Card("ann-saved", "ann", RecordingState.Saved, hoursAgo: 5));

        IRenderedComponent<Home> cut = context.Render<Home>();

        Assert.Null(Heading(cut, "Expiring soon"));
        Assert.Empty(cut.FindAll("[data-expiring-row]"));
    }

    [Fact]
    public async Task A_kept_or_open_session_never_joins_the_row()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out TestLibraryView view);
        Seed(view,
            Expiring("ann-kept", "ann", hoursUntil: 3) with { ExpiresAt = null, IsKept = true },
            Card("ann-live", "ann", RecordingState.Recording, hoursAgo: 40));

        IRenderedComponent<Home> cut = context.Render<Home>();

        Assert.Null(Heading(cut, "Expiring soon"));
    }

    [Fact]
    public async Task A_viewer_gets_no_keep_button_and_an_admin_keeps_from_the_card()
    {
        await using BunitContext viewer = HomePlayerTests.CreateContext(out _, out TestLibraryView viewerView);
        Seed(viewerView, Expiring("ann-soon", "ann", hoursUntil: 3));
        Assert.Empty(viewer.Render<Home>().FindAll("[data-card-keep]"));

        await using BunitContext admin = HomePlayerTests.CreateContext(
            out _, out TestLibraryView adminView, signedIn: true);
        var recordingAdmin = (TestRecordingAdmin)admin.Services
            .GetRequiredService<StreamKeepr.Infrastructure.Storage.IRecordingAdmin>();
        Seed(adminView, Expiring("ann-soon", "ann", hoursUntil: 3));
        IRenderedComponent<Home> cut = admin.Render<Home>();

        IElement keep = cut.Find("[data-card-keep]");
        Assert.Equal("Keep recording: Recording", keep.GetAttribute("aria-label"));
        // The button sits beside the card link, never inside it.
        Assert.Null(keep.Closest("a"));
        keep.Click();

        var (id, kept, user) = Assert.Single(recordingAdmin.Keeps);
        Assert.Equal("ann-soon", id);
        Assert.True(kept);
        Assert.True(user.Identity!.IsAuthenticated);
    }

    [Fact]
    public async Task A_keep_made_elsewhere_removes_the_card_on_the_librarys_change()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out TestLibraryView view);
        Seed(view, Expiring("ann-soon", "ann", hoursUntil: 3), Expiring("bob-soon", "bob", hoursUntil: 4));
        IRenderedComponent<Home> cut = context.Render<Home>();
        Assert.Equal(["ann-soon", "bob-soon"], CardIds(cut, "Expiring soon"));

        Seed(view, Expiring("ann-soon", "ann", hoursUntil: 3) with { ExpiresAt = null, IsKept = true },
            Expiring("bob-soon", "bob", hoursUntil: 4));
        view.RaiseChanged();

        cut.WaitForAssertion(() => Assert.Equal(["bob-soon"], CardIds(cut, "Expiring soon")));
    }

    [Fact]
    public async Task A_session_joins_the_row_as_its_expiry_crosses_the_24_hour_edge_and_the_countdown_follows()
    {
        await using BunitContext context = HomePlayerTests.CreateContext(out _, out TestLibraryView view);
        var clock = (Microsoft.Extensions.Time.Testing.FakeTimeProvider)context.Services.GetRequiredService<TimeProvider>();
        Seed(view, Expiring("ann-soon", "ann", hoursUntil: 24, minutes: 30));
        IRenderedComponent<Home> cut = context.Render<Home>();
        Assert.Null(Heading(cut, "Expiring soon"));

        clock.Advance(TimeSpan.FromMinutes(31));

        cut.WaitForAssertion(() => Assert.Equal(["ann-soon"], CardIds(cut, "Expiring soon")));
        Assert.Equal("Ann A · Expires in 23h 59m",
            Cards(cut, "Expiring soon")[0].QuerySelector("[data-card-meta]")!.TextContent);
    }

    private static IElement? Heading(IRenderedComponent<Home> cut, string name) =>
        cut.FindAll("h2").SingleOrDefault(heading => heading.TextContent.Trim() == name);

    private static IReadOnlyList<IElement> Cards(IRenderedComponent<Home> cut, string row)
    {
        string id = Heading(cut, row)!.Id!;
        IElement? list = cut.FindAll($"ul[aria-labelledby='{id}']").SingleOrDefault();
        return list is null ? [] : [.. list.QuerySelectorAll("li > a[data-recording-id]")];
    }

    private static IReadOnlyList<string> CardIds(IRenderedComponent<Home> cut, string row) =>
        [.. Cards(cut, row).Select(card => card.GetAttribute("data-recording-id")!)];

    private static void Seed(TestLibraryView view, params RecordingView[] recordings)
    {
        view.StreamerItems =
        [
            new StreamerView("ann", "Ann A", null, false, false, true, 0, null),
            new StreamerView("bob", "Bob B", null, false, false, true, 0, null),
        ];
        view.RecordingsByLogin.Clear();
        foreach (IGrouping<string, RecordingView> group in recordings.GroupBy(recording => recording.StreamerLogin))
            view.RecordingsByLogin[group.Key] = [.. group];
    }

    private static RecordingView Expiring(string id, string login, int hoursUntil, int minutes = 0) =>
        Card(id, login, RecordingState.Saved, hoursAgo: 60) with
        {
            EndedAt = Now.AddHours(-58),
            ExpiresAt = Now.AddHours(hoursUntil).AddMinutes(minutes),
        };

    private static RecordingView Card(string id, string login, RecordingState state, int hoursAgo) =>
        RecordingCardTests.Recording(id, state, startedAt: Now.AddHours(-hoursAgo), login: login);
}
