using StreamKeepr.Infrastructure.Media;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// The rules for a session's audio-only rendition (ADR-0023): where its index lives and when the
/// session offers it. The rendition is best effort, so nothing here may fail the media it sits
/// beside; a session that does not meet the rule simply does not offer audio-only mode.
/// </summary>
internal static class AudioRendition
{
    /// <summary>The audio-only session index, beside the audio-only part playlists it stitches.</summary>
    public static string IndexPath(string sessionDirectory) =>
        Path.Combine(PartFiles.AudioDirectory(sessionDirectory), SessionStore.IndexFileName);

    /// <summary>
    /// True when the rendition is offered for these parts: there is media, and every media part
    /// with segments has a whole audio-only part playlist with segments. One missing part would
    /// leave a hole the media does not have, so the playhead could no longer carry across a switch.
    /// </summary>
    public static bool Covers(IReadOnlyCollection<int> mediaParts, IReadOnlySet<int> audioParts)
    {
        ArgumentNullException.ThrowIfNull(mediaParts);
        ArgumentNullException.ThrowIfNull(audioParts);
        return mediaParts.Count > 0 && mediaParts.All(audioParts.Contains);
    }

    /// <summary>
    /// The audio-only part playlists to stitch beside <paramref name="mediaParts"/>, in the same
    /// order, or null when the session does not offer the rendition. Only healthy audio parts
    /// count: a part that is unreadable, not whole, or has no segment never stands in for media.
    /// </summary>
    public static IReadOnlyList<PartPlaylist>? Match(
        IReadOnlyList<PartPlaylist> mediaParts, SessionPartsRead audio)
    {
        ArgumentNullException.ThrowIfNull(mediaParts);
        ArgumentNullException.ThrowIfNull(audio);

        Dictionary<int, PartRead> healthy = audio.Parts
            .Where(part => part.Health == PartHealth.Healthy)
            .ToDictionary(part => part.PartNumber);

        if (!Covers(mediaParts.Select(part => part.PartNumber).ToArray(), healthy.Keys.ToHashSet()))
            return null;

        return mediaParts
            .Select(part => new PartPlaylist(part.PartNumber, healthy[part.PartNumber].Text))
            .ToArray();
    }
}
