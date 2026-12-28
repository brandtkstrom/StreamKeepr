namespace StreamKeepr.Ui;

/// <summary>One recording the end card offers, as the player module draws it.</summary>
/// <param name="Href">Its watch URL with the one-shot play intent: an ordinary library selection.</param>
public sealed record EndCardRecording(
    string Id, string Title, string Streamer, string Date, string? ThumbnailUrl, string Href);

/// <summary>What the end card offers (#490). Equal by content, so the player is told only of changes.</summary>
public sealed record EndCardView(EndCardRecording? Next, IReadOnlyList<EndCardRecording> Suggestions)
{
    public bool Equals(EndCardView? other) =>
        other is not null && Next == other.Next && Suggestions.SequenceEqual(other.Suggestions);

    public override int GetHashCode() =>
        Suggestions.Aggregate(HashCode.Combine(Next), HashCode.Combine);
}
