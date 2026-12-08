using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Components.Web;
using StreamKeepr.Components.Features.Details;
using StreamKeepr.Components.Features.Player;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Ui;
using static StreamKeepr.Tests.Ui.RecordingDetailsTests;

namespace StreamKeepr.Tests.Ui;

/// <summary>Custom chapters in the chapter list: styling, inline rename and inline delete (#463).</summary>
public sealed class ChapterListTests
{
    private static readonly Chapter Automatic = new(60, "Intro", "Food");
    private static readonly Chapter Custom = new(90, "Boss fight", "") { CustomId = 7 };

    [Fact]
    public async Task Custom_rows_carry_an_accent_timecode_and_a_Custom_label_and_automatic_rows_stay_read_only()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);

        IRenderedComponent<ChapterList> cut = RenderChapters(context, Recording(chapters: [Automatic, Custom]));

        var seeks = cut.FindAll("[data-chapter]");
        Assert.Equal(2, seeks.Count);
        Assert.False(seeks[0].HasAttribute("data-chapter-custom"));
        Assert.Empty(seeks[0].QuerySelectorAll("[data-chapter-custom-label]"));
        Assert.Contains("Food", seeks[0].TextContent);

        Assert.True(seeks[1].HasAttribute("data-chapter-custom"));
        Assert.Equal("Custom", seeks[1].QuerySelector("[data-chapter-custom-label]")?.TextContent.Trim());

        // Only the custom row has the edit and delete controls, and they sit beside its seek
        // button, never inside it, so using them cannot seek.
        var edit = cut.Find("[data-chapter-edit]");
        var delete = cut.Find("[data-chapter-delete]");
        Assert.Equal("Rename chapter Boss fight", edit.GetAttribute("aria-label"));
        Assert.Equal("Delete chapter Boss fight", delete.GetAttribute("aria-label"));
        Assert.Single(cut.FindAll("[data-chapter-edit]"));
        Assert.Single(cut.FindAll("[data-chapter-delete]"));
        Assert.Null(edit.Closest("[data-chapter]"));
        Assert.Null(delete.Closest("[data-chapter]"));
    }

    [Fact]
    public async Task Signed_out_the_custom_row_has_no_edit_or_delete_controls()
    {
        await using BunitContext context = CreateContext(out _, signedIn: false);

        IRenderedComponent<ChapterList> cut = RenderChapters(context, Recording(chapters: [Automatic, Custom]));

        Assert.True(cut.FindAll("[data-chapter]")[1].HasAttribute("data-chapter-custom"));
        Assert.Empty(cut.FindAll("[data-chapter-edit]"));
        Assert.Empty(cut.FindAll("[data-chapter-delete]"));
    }

    [Fact]
    public async Task Rename_edits_the_title_inline_and_saves_on_enter_without_seeking()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        List<double> seeks = AttachSeeks(context);
        TestRecordingAdmin admin = Admin(context);
        IRenderedComponent<ChapterList> cut = RenderChapters(context, Recording(chapters: [Automatic, Custom]));

        cut.Find("[data-chapter-edit]").Click();

        var input = cut.Find("[data-chapter-rename] input");
        Assert.Equal("Boss fight", input.GetAttribute("value"));
        Assert.Equal("Chapter title", input.GetAttribute("aria-label"));
        input.Input("  Final boss  ");
        cut.Find("[data-chapter-rename]").Submit();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-chapter-rename]")));
        var rename = Assert.Single(admin.ChapterRenames);
        Assert.Equal(("r1", 7L, "  Final boss  "), (rename.RecordingId, rename.ChapterId, rename.Title));
        Assert.True(rename.User.Identity?.IsAuthenticated);
        Assert.Empty(seeks);
    }

    [Fact]
    public async Task Escape_cancels_a_rename()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        TestRecordingAdmin admin = Admin(context);
        IRenderedComponent<ChapterList> cut = RenderChapters(context, Recording(chapters: [Custom]));

        cut.Find("[data-chapter-edit]").Click();
        cut.Find("[data-chapter-rename] input").Input("Something else");
        cut.Find("[data-chapter-rename] input").KeyDown("Escape");

        Assert.Empty(cut.FindAll("[data-chapter-rename]"));
        Assert.Empty(admin.ChapterRenames);
        Assert.Contains("Boss fight", cut.Find("[data-chapter]").TextContent);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("")]
    public async Task A_blank_rename_stays_open_with_the_title_rule_and_never_reaches_the_store(string title)
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        TestRecordingAdmin admin = Admin(context);
        IRenderedComponent<ChapterList> cut = RenderChapters(context, Recording(chapters: [Custom]));

        cut.Find("[data-chapter-edit]").Click();
        cut.Find("[data-chapter-rename] input").Input(title);
        cut.Find("[data-chapter-rename]").Submit();

        Assert.Equal(ChapterEdits.TitleRule, cut.Find("[data-chapter-rename] [role='alert']").TextContent.Trim());
        Assert.Empty(admin.ChapterRenames);
    }

    [Fact]
    public async Task A_title_over_120_characters_is_refused()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        TestRecordingAdmin admin = Admin(context);
        IRenderedComponent<ChapterList> cut = RenderChapters(context, Recording(chapters: [Custom]));

        cut.Find("[data-chapter-edit]").Click();
        cut.Find("[data-chapter-rename] input").Input(new string('a', 121));
        cut.Find("[data-chapter-rename]").Submit();

        Assert.Equal(ChapterEdits.TitleRule, cut.Find("[data-chapter-rename] [role='alert']").TextContent.Trim());
        Assert.Empty(admin.ChapterRenames);
    }

    [Fact]
    public async Task A_failed_rename_stays_open_with_the_error_and_the_typed_title()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        TestRecordingAdmin admin = Admin(context);
        admin.ChapterFailure = new KeyNotFoundException("gone");
        IRenderedComponent<ChapterList> cut = RenderChapters(context, Recording(chapters: [Custom]));

        cut.Find("[data-chapter-edit]").Click();
        cut.Find("[data-chapter-rename] input").Input("Final boss");
        cut.Find("[data-chapter-rename]").Submit();

        cut.WaitForAssertion(() =>
            Assert.Equal(ChapterEdits.NotFound, cut.Find("[data-chapter-rename] [role='alert']").TextContent.Trim()));
        Assert.Equal("Final boss", cut.Find("[data-chapter-rename] input").GetAttribute("value"));
    }

    [Fact]
    public async Task While_a_rename_saves_the_edit_cannot_be_cancelled_or_swapped_and_its_error_stays_on_it()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        TestRecordingAdmin admin = Admin(context);
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        admin.ChapterRenameGate = gate.Task;
        admin.ChapterFailure = new KeyNotFoundException("gone");
        IRenderedComponent<ChapterList> cut = RenderChapters(context, Recording(chapters: [Custom]));

        cut.Find("[data-chapter-edit]").Click();
        cut.Find("[data-chapter-rename] input").Input("Final boss");
        cut.Find("[data-chapter-rename]").Submit();

        Assert.True(cut.Find("[data-chapter-rename-cancel]").HasAttribute("disabled"));
        cut.Find("[data-chapter-rename] input").KeyDown(new KeyboardEventArgs { Key = "Escape" });
        Assert.Single(cut.FindAll("[data-chapter-rename]"));

        gate.SetResult();

        cut.WaitForAssertion(() =>
            Assert.Equal(ChapterEdits.NotFound, cut.Find("[data-chapter-rename] [role='alert']").TextContent.Trim()));
        Assert.False(cut.Find("[data-chapter-rename-cancel]").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Delete_asks_inline_and_cancel_keeps_the_chapter()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        List<double> seeks = AttachSeeks(context);
        TestRecordingAdmin admin = Admin(context);
        IRenderedComponent<ChapterList> cut = RenderChapters(context, Recording(chapters: [Custom]));

        cut.Find("[data-chapter-delete]").Click();

        var confirm = cut.Find("[data-chapter-delete-confirm]");
        Assert.Equal(["Delete", "Cancel"], confirm.QuerySelectorAll("button").Select(b => b.TextContent.Trim()));
        Assert.Empty(cut.FindAll("[data-chapter-edit]"));

        cut.Find("[data-chapter-delete-cancel]").Click();

        Assert.Empty(cut.FindAll("[data-chapter-delete-confirm]"));
        Assert.Single(cut.FindAll("[data-chapter-delete]"));
        Assert.Empty(admin.ChapterDeletes);
        Assert.Empty(seeks);
    }

    [Fact]
    public async Task Confirming_delete_deletes_the_custom_chapter()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        TestRecordingAdmin admin = Admin(context);
        IRenderedComponent<ChapterList> cut = RenderChapters(context, Recording(chapters: [Automatic, Custom]));

        cut.Find("[data-chapter-delete]").Click();
        cut.Find("[data-chapter-delete-confirm-button]").Click();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-chapter-delete-confirm]")));
        var delete = Assert.Single(admin.ChapterDeletes);
        Assert.Equal(("r1", 7L), (delete.RecordingId, delete.ChapterId));
    }

    [Fact]
    public async Task A_failed_delete_keeps_the_confirmation_open_with_the_error()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        TestRecordingAdmin admin = Admin(context);
        admin.ChapterFailure = new InvalidOperationException("store down");
        IRenderedComponent<ChapterList> cut = RenderChapters(context, Recording(chapters: [Custom]));

        cut.Find("[data-chapter-delete]").Click();
        cut.Find("[data-chapter-delete-confirm-button]").Click();

        cut.WaitForAssertion(() =>
            Assert.Equal(ChapterEdits.DeleteFailed, cut.Find("[data-chapter-delete-confirm] [role='alert']").TextContent.Trim()));
    }

    [Fact]
    public async Task A_rename_shows_in_the_list_when_the_library_entry_updates()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        RecordingView recording = Recording(chapters: [Automatic, Custom]);
        IRenderedComponent<ChapterList> cut = RenderChapters(context, recording);

        cut.Render(p => p.Add(c => c.Recording, recording with
        {
            Chapters = [Automatic, Custom with { Title = "Final boss" }],
        }));

        Assert.Contains("Final boss", cut.FindAll("[data-chapter]")[1].TextContent);
        Assert.Equal("Rename chapter Final boss", cut.Find("[data-chapter-edit]").GetAttribute("aria-label"));
    }

    [Fact]
    public async Task The_Chapters_panel_appears_with_the_first_chapter_and_leaves_with_the_last()
    {
        await using BunitContext context = CreateContext(out _, signedIn: true);
        RecordingView recording = Recording(chapters: []);
        IRenderedComponent<ChaptersPanel> cut = RenderPanel(context, recording);
        Assert.Empty(cut.FindAll("[data-chapters-panel]"));

        cut.Render(p => p.Add(c => c.Recording, recording with { Chapters = [Custom] }));
        Assert.Equal("1 chapter", cut.Find("[data-chapter-count]").TextContent.Trim());
        Assert.Single(cut.FindAll("[data-chapter-edit]"));

        cut.Render(p => p.Add(c => c.Recording, recording with { Chapters = [] }));
        Assert.Empty(cut.FindAll("[data-chapters-panel]"));
    }

    private static TestRecordingAdmin Admin(BunitContext context) =>
        (TestRecordingAdmin)context.Services.GetRequiredService<IRecordingAdmin>();

    private static List<double> AttachSeeks(BunitContext context)
    {
        var seeks = new List<double>();
        context.Services.GetRequiredService<PlayerBridge>().Attach(seconds =>
        {
            seeks.Add(seconds);
            return ValueTask.CompletedTask;
        });
        return seeks;
    }
}
