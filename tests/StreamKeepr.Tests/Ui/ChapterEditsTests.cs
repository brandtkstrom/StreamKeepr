using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

public sealed class ChapterEditsTests
{
    private static readonly Task<AuthenticationState> SignedIn = Task.FromResult(
        new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "test"))));

    private static Task<string?> Add(Exception failure) =>
        ChapterEdits.AddAsync(
            new TestRecordingAdmin { ChapterFailure = failure }, SignedIn, "rec", 12, "Title", NullLogger.Instance);

    [Fact]
    public async Task A_title_rejected_by_the_store_shows_the_title_rule()
    {
        Assert.Equal(ChapterEdits.TitleRule, await Add(new ArgumentException("bad", "title")));
    }

    [Fact]
    public async Task A_position_rejected_by_the_store_shows_the_position_rule()
    {
        Assert.Equal(ChapterEdits.PositionRule, await Add(new ArgumentOutOfRangeException("seconds")));
    }

    [Theory]
    [InlineData("recordingId")]
    [InlineData("user")]
    public async Task An_argument_error_about_anything_else_is_a_plain_failure_not_a_title_problem(string parameter)
    {
        Assert.Equal(ChapterEdits.Failed, await Add(new ArgumentException("bad", parameter)));
        Assert.Equal(ChapterEdits.Failed, await Add(new ArgumentOutOfRangeException(parameter)));
    }

    [Fact]
    public async Task A_failed_delete_says_the_chapter_could_not_be_deleted()
    {
        string? error = await ChapterEdits.DeleteAsync(
            new TestRecordingAdmin { ChapterFailure = new IOException("disk") }, SignedIn, "rec", 1, NullLogger.Instance);

        Assert.Equal(ChapterEdits.DeleteFailed, error);
    }
}
