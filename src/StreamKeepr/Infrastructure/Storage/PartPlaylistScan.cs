using StreamKeepr.Infrastructure.Media;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>Fresh metadata for one part file, cheap enough to collect on every refresh.</summary>
internal readonly record struct PartFileObservation(
    int PartNumber,
    string Path,
    long Length,
    long LastWriteTicks)
{
    /// <summary>
    /// True when <paramref name="other"/> is the same part with the same length and last write, so
    /// a read of it is still current. The folder is compared once by the caller, not here.
    /// </summary>
    public bool Matches(PartFileObservation other) =>
        PartNumber == other.PartNumber
        && Length == other.Length
        && LastWriteTicks == other.LastWriteTicks;
}

/// <summary>
/// Lists a session folder's part playlists in one pass. Shared by every reader of part files;
/// each keeps its own parsing, error handling and caching on top of the observations.
/// </summary>
internal static class PartPlaylistScan
{
    /// <summary>
    /// Every valid part playlist in <paramref name="directory"/>, in ascending part order, or none
    /// when the folder does not exist. Reads no content and takes no lock. Invalid
    /// <c>p*.m3u8</c> names and part 0 are skipped, with a warning only when
    /// <paramref name="logger"/> is supplied, so periodic readers stay quiet.
    /// </summary>
    public static IReadOnlyList<PartFileObservation> Observe(string directory, ILogger? logger = null)
    {
        var info = new DirectoryInfo(directory);
        if (!info.Exists)
            return [];

        var observations = new List<PartFileObservation>();
        foreach (FileInfo file in info.EnumerateFiles(PartFiles.PlaylistGlob))
        {
            if (!PartFiles.TryParsePlaylist(file.Name, out int part))
            {
                logger?.LogWarning(
                    "Ignoring part playlist {File}; part names are p001.m3u8 through p999.m3u8.",
                    file.FullName);
                continue;
            }

            if (!PartFiles.IsValidPart(part))
            {
                logger?.LogWarning("Ignoring part playlist {File}; part numbers start at 1.", file.FullName);
                continue;
            }

            observations.Add(new PartFileObservation(
                part, file.FullName, file.Length, file.LastWriteTimeUtc.Ticks));
        }

        observations.Sort((left, right) => left.PartNumber.CompareTo(right.PartNumber));
        return observations;
    }
}
