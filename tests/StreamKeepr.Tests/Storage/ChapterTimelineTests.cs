using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Storage;

public sealed class ChapterTimelineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 10, 16, 35, 0, TimeSpan.Zero);

    [Fact]
    public void Without_custom_chapters_the_automatic_chapters_come_back_unchanged()
    {
        Chapter[] automatic = [new(5.5, "One", "Game"), new(9, "Two", "Game")];

        IReadOnlyList<Chapter> merged = ChapterTimeline.Merge(automatic, []);

        Assert.Equal(automatic, merged);
        Assert.All(merged, chapter => Assert.False(chapter.IsCustom));
    }

    [Fact]
    public void Custom_chapters_interleave_with_automatic_chapters_by_whole_second_position()
    {
        Chapter[] automatic = [new(30.4, "Auto 30", "Game"), new(90, "Auto 90", "Game")];
        CustomChapter[] custom =
        [
            new(1, 60, "Custom 60", T0),
            new(2, 0, "Custom 0", T0.AddSeconds(1)),
            new(3, 120, "Custom 120", T0.AddSeconds(2)),
        ];

        IReadOnlyList<Chapter> merged = ChapterTimeline.Merge(automatic, custom);

        Assert.Equal(
            ["Custom 0", "Auto 30", "Custom 60", "Auto 90", "Custom 120"],
            merged.Select(chapter => chapter.Title));
    }

    [Fact]
    public void At_the_same_whole_second_automatic_chapters_come_first_then_custom_by_creation_order()
    {
        // 42.9 floors to 42, so it ties with the custom chapters at 42.
        Chapter[] automatic = [new(42.9, "Auto", "Game")];
        CustomChapter[] custom =
        [
            new(7, 42, "Created second", T0.AddSeconds(5)),
            new(3, 42, "Created first", T0),
            new(9, 42, "Created third", T0.AddSeconds(5)),
        ];

        IReadOnlyList<Chapter> merged = ChapterTimeline.Merge(automatic, custom);

        Assert.Equal(
            ["Auto", "Created first", "Created second", "Created third"],
            merged.Select(chapter => chapter.Title));
    }

    [Fact]
    public void Automatic_chapters_keep_their_own_order_when_they_share_a_second()
    {
        Chapter[] automatic = [new(10.8, "First", "A"), new(10.2, "Second", "B")];

        IReadOnlyList<Chapter> merged = ChapterTimeline.Merge(automatic, [new(1, 10, "Custom", T0)]);

        Assert.Equal(["First", "Second", "Custom"], merged.Select(chapter => chapter.Title));
    }

    [Fact]
    public void A_custom_chapter_carries_its_id_kind_and_no_game()
    {
        Chapter chapter = Assert.Single(ChapterTimeline.Merge([], [new(12, 75, "Boss fight", T0)]));

        Assert.True(chapter.IsCustom);
        Assert.Equal(12, chapter.CustomId);
        Assert.Equal(75, chapter.StartSeconds);
        Assert.Equal("Boss fight", chapter.Title);
        Assert.Equal("", chapter.Game);
    }

    [Fact]
    public void An_automatic_chapter_has_no_custom_id()
    {
        var chapter = new Chapter(3, "Auto", "Game");

        Assert.False(chapter.IsCustom);
        Assert.Null(chapter.CustomId);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0.999, 0)]
    [InlineData(61.5, 61)]
    [InlineData(3600, 3600)]
    public void A_position_floors_to_whole_seconds(double seconds, int expected) =>
        Assert.Equal(expected, CustomChapterInput.Position(seconds));

    [Theory]
    [InlineData(-0.001)]
    [InlineData(-5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(1e12)]
    public void A_negative_non_finite_or_out_of_range_position_is_rejected(double seconds) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => CustomChapterInput.Position(seconds));

    [Theory]
    [InlineData("Boss fight", "Boss fight")]
    [InlineData("  padded \t", "padded")]
    [InlineData("x", "x")]
    public void A_title_is_trimmed(string title, string expected) =>
        Assert.Equal(expected, CustomChapterInput.Title(title));

    [Fact]
    public void A_title_of_exactly_120_characters_is_accepted_after_trimming() =>
        Assert.Equal(120, CustomChapterInput.Title("  " + new string('a', 120) + "  ").Length);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\n")]
    [InlineData(null)]
    public void A_blank_title_is_rejected(string? title) =>
        Assert.Throws<ArgumentException>(() => CustomChapterInput.Title(title!));

    [Fact]
    public void A_title_over_120_characters_is_rejected() =>
        Assert.Throws<ArgumentException>(() => CustomChapterInput.Title(new string('a', 121)));
}
