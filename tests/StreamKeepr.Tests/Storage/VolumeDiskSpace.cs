using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Storage;

/// <summary>
/// Free and total bytes per volume, so a test can fill the recordings and database volumes
/// separately. A path belongs to the volume with the longest matching root.
/// </summary>
internal sealed class VolumeDiskSpace : IDiskSpace
{
    private readonly List<(string Root, long Free, long Total)> _volumes = [];

    public VolumeDiskSpace Volume(string root, long freeBytes, long totalBytes)
    {
        _volumes.Add((Path.GetFullPath(root), freeBytes, totalBytes));
        return this;
    }

    public long AvailableFreeSpace(string path) => Find(path).Free;

    public long TotalSize(string path) => Find(path).Total;

    private (string Root, long Free, long Total) Find(string path)
    {
        string full = Path.GetFullPath(path);
        foreach (var volume in _volumes.OrderByDescending(volume => volume.Root.Length))
        {
            string prefix = volume.Root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full == volume.Root || full.StartsWith(prefix, StringComparison.Ordinal))
                return volume;
        }

        throw new InvalidOperationException($"No test volume holds '{path}'.");
    }
}
