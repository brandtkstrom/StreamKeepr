using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// Answers whether there is enough free space to start another part: the recordings volume
/// must keep <c>Storage:MinFreeGb</c> free for media, and the database volume
/// <c>Storage:DatabaseMinFreeGb</c> for the record store that describes it (ADR-0014). The
/// coordinator checks this before every part; a full disk ends the part normally. On a host
/// where both live on one volume, both thresholds apply to the same free space.
/// </summary>
public sealed class DiskGuard(IOptions<StorageOptions> storage, IDiskSpace diskSpace)
{
    public const long BytesPerGib = 1024L * 1024 * 1024;

    /// <summary>Free bytes on the recordings volume; the storage meter shows these.</summary>
    public long FreeBytes => diskSpace.AvailableFreeSpace(storage.Value.RecordingsRoot);

    public long TotalBytes => diskSpace.TotalSize(storage.Value.RecordingsRoot);

    /// <summary>The configured <c>Storage:MinFreeGb</c> below which no new part starts.</summary>
    public int MinFreeGb => storage.Value.MinFreeGb;

    /// <summary>Free bytes on the volume that holds the record store.</summary>
    public long DatabaseFreeBytes => diskSpace.AvailableFreeSpace(storage.Value.DatabaseDirectory);

    /// <summary>The configured <c>Storage:DatabaseMinFreeGb</c> below which no new part starts.</summary>
    public int DatabaseMinFreeGb => storage.Value.DatabaseMinFreeGb;

    public bool HasRoomToRecord() =>
        HasRoom(FreeBytes, MinFreeGb) && HasRoom(DatabaseFreeBytes, DatabaseMinFreeGb);

    public static bool HasRoom(long freeBytes, int minFreeGb)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(freeBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(minFreeGb, 1);
        return freeBytes >= minFreeGb * BytesPerGib;
    }
}
