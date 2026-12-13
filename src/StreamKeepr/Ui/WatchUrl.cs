using System.Diagnostics.CodeAnalysis;
using StreamKeepr.Configuration;

namespace StreamKeepr.Ui;

/// <summary>
/// The canonical address of a recording: <c>/r/{channel}/{streamId}</c>. It names the broadcast —
/// the streamer's login and the Twitch stream id — rather than an internal record id, so a link
/// means the same thing to the streamer as it does to the library and survives a change of record
/// identity. See <c>docs/plans/watch-url.md</c>.
/// </summary>
public static class WatchUrl
{
    /// <summary>The prefix every watch URL starts with.</summary>
    public const string Prefix = "/r/";

    /// <summary>
    /// The canonical path of one recording. The channel is the streamer's login, normalized by the
    /// one login rule (<see cref="TwitchLogin.Normalize"/>), so two spellings of one login never
    /// both address a recording.
    /// </summary>
    public static string For(string channel, string streamId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);
        return $"{Prefix}{Uri.EscapeDataString(TwitchLogin.Normalize(channel))}/{Uri.EscapeDataString(streamId)}";
    }

    /// <summary>
    /// The older one-segment address, <c>/r/{recordingId}</c>. A recording that predates the stream
    /// id column has no canonical address, so this is the address it is listed under; it is answered
    /// rather than redirected, because there is nothing to redirect it to.
    /// </summary>
    public static string ByRecordingId(string recordingId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordingId);
        return $"{Prefix}{Uri.EscapeDataString(recordingId)}";
    }

    /// <summary>
    /// Reads the two-segment form. A one-segment <c>/r/{recordingId}</c> is deliberately not this
    /// shape: it is the older address and is not part of the canonical contract. Both segments must
    /// be present, and the stream id must be digits, because that is what a Twitch stream id is.
    /// </summary>
    public static bool TryParse(
        string? path,
        [NotNullWhen(true)] out string? channel,
        [NotNullWhen(true)] out string? streamId)
    {
        channel = null;
        streamId = null;
        if (path is null || !path.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        string[] segments = path[Prefix.Length..].Split('/');
        if (segments.Length != 2 || segments[0].Length == 0 || segments[1].Length == 0)
            return false;
        if (!segments[1].All(char.IsAsciiDigit))
            return false;

        channel = Uri.UnescapeDataString(segments[0]);
        streamId = segments[1];
        return true;
    }

    /// <summary>
    /// Reads a recording address in either shape, given a full URI or a bare path. Exactly one of
    /// the out values is set: the stream id for the canonical form, the recording id for the older
    /// one-segment form. False when the URI addresses no recording, including a three-segment path.
    /// </summary>
    public static bool TryAddress(string? uri, out string? recordingId, out string? streamId)
    {
        recordingId = null;
        streamId = null;
        if (uri is null)
            return false;

        string path = LibraryUrl.PathOf(uri);
        if (TryParse(path, out _, out string? canonical))
        {
            streamId = canonical;
            return true;
        }

        if (!path.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        string[] segments = path[Prefix.Length..].Split('/');
        if (segments.Length != 1 || segments[0].Length == 0)
            return false;

        recordingId = Uri.UnescapeDataString(segments[0]);
        return true;
    }
}
