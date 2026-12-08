namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// A chapter on the stitched playlist timeline (GLOSSARY: Chapter). An automatic chapter is a
/// title/game change and has no <see cref="CustomId"/>; a custom chapter was added by an admin,
/// carries the id that renames or deletes it, and has an empty <see cref="Game"/>.
/// </summary>
public sealed record Chapter(double StartSeconds, string Title, string Game)
{
    /// <summary>The custom chapter's record-store id; null for an automatic chapter.</summary>
    public long? CustomId { get; init; }

    public bool IsCustom => CustomId is not null;

    public static Chapter Custom(CustomChapter chapter)
    {
        ArgumentNullException.ThrowIfNull(chapter);
        return new Chapter(chapter.StartSeconds, chapter.Title, "") { CustomId = chapter.Id };
    }
}

/// <summary>
/// A custom chapter as the record store holds it: a whole-second position, a validated title
/// (<see cref="CustomChapterInput"/>), and the creation time that orders chapters sharing a second.
/// </summary>
public sealed record CustomChapter(long Id, int StartSeconds, string Title, DateTimeOffset CreatedAt);

/// <summary>Merges automatic and custom chapters into the one chapter timeline of a recording.</summary>
public static class ChapterTimeline
{
    /// <summary>
    /// Every chapter ordered by whole-second position. Within one second, automatic chapters come
    /// first in their given order, then custom chapters by creation time (id breaks ties).
    /// </summary>
    public static IReadOnlyList<Chapter> Merge(
        IReadOnlyList<Chapter> automatic, IReadOnlyCollection<CustomChapter> custom)
    {
        ArgumentNullException.ThrowIfNull(automatic);
        ArgumentNullException.ThrowIfNull(custom);
        if (custom.Count == 0)
            return automatic;

        var automaticEntries = automatic.Select((chapter, order) =>
            (Second: Math.Floor(chapter.StartSeconds), Kind: 0, Order: order, Chapter: chapter));
        var customEntries = custom
            .OrderBy(chapter => chapter.CreatedAt)
            .ThenBy(chapter => chapter.Id)
            .Select((chapter, order) =>
                (Second: (double)chapter.StartSeconds, Kind: 1, Order: order, Chapter: Chapter.Custom(chapter)));

        return automaticEntries
            .Concat(customEntries)
            .OrderBy(entry => entry.Second)
            .ThenBy(entry => entry.Kind)
            .ThenBy(entry => entry.Order)
            .Select(entry => entry.Chapter)
            .ToArray();
    }
}

/// <summary>The rules a custom chapter's position and title must meet before they are stored.</summary>
public static class CustomChapterInput
{
    public const int MaxTitleLength = 120;

    /// <summary>The position floored to whole seconds.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative, not finite, or too large.</exception>
    public static int Position(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || seconds >= int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(seconds), seconds, "A chapter position must be a finite, non-negative number of seconds.");
        }

        return (int)Math.Floor(seconds);
    }

    /// <summary>The title without surrounding whitespace.</summary>
    /// <exception cref="ArgumentException">Blank, or longer than <see cref="MaxTitleLength"/> once trimmed.</exception>
    public static string Title(string title)
    {
        string trimmed = title?.Trim() ?? "";
        if (trimmed.Length is 0 or > MaxTitleLength)
        {
            throw new ArgumentException(
                $"A chapter title must be 1 to {MaxTitleLength} characters.", nameof(title));
        }

        return trimmed;
    }
}
