using System.Diagnostics.CodeAnalysis;
using StreamKeepr.Configuration;
using StreamKeepr.Domain;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// The one containment rule for paths under the recordings root. The <c>/media</c> allowlist
/// (ADR-0002) resolves raw segments through <see cref="TryResolve"/>; every session folder is
/// resolved through <see cref="TryResolveSession"/>, so a traversal fix cannot land in only one
/// place.
/// </summary>
internal static class RecordingsPath
{
    /// <summary>
    /// Resolves <paramref name="segments"/> under <paramref name="recordingsRoot"/>. Returns false,
    /// never throwing, when the path is malformed or does not stay strictly inside the root.
    /// </summary>
    public static bool TryResolve(
        string recordingsRoot, IReadOnlyList<string> segments, out string candidate)
    {
        candidate = "";

        try
        {
            string root = Path.GetFullPath(recordingsRoot);
            string prefix = Path.EndsInDirectorySeparator(root)
                ? root
                : root + Path.DirectorySeparatorChar;
            string resolved = Path.GetFullPath(Path.Combine([root, .. segments]));

            if (!resolved.StartsWith(prefix, StringComparison.Ordinal))
                return false;

            candidate = resolved;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
            or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// Resolves a session folder from a channel and session id, rejecting any segment that is not
    /// a valid Twitch login or session id before touching the file system. On success
    /// <paramref name="directory"/> is a full path with no trailing separator, so it is canonical
    /// enough to key per-session locks.
    /// </summary>
    public static bool TryResolveSession(
        string recordingsRoot,
        [NotNullWhen(true)] string? channel,
        [NotNullWhen(true)] string? id,
        out string directory)
    {
        directory = "";
        if (!TwitchLogin.IsValid(channel)
            || !Session.IsValidId(id)
            || !TryResolve(recordingsRoot, [channel, id], out string resolved))
        {
            return false;
        }

        directory = Path.TrimEndingDirectorySeparator(resolved);
        return true;
    }

    /// <summary>
    /// Canonicalises a folder that was built rather than resolved — absolute, no trailing
    /// separator. Two spellings of one folder must produce one string, because it keys the
    /// session's lock.
    /// </summary>
    public static string Canonical(string directory) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
}
