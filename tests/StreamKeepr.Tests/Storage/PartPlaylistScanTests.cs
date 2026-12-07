using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Storage;

public sealed class PartPlaylistScanTests
{
    [Fact]
    public void Observes_valid_parts_in_ascending_numeric_order()
    {
        using var directory = new TempDirectory();
        foreach (string name in new[] { "p010.m3u8", "p002.m3u8", "p001.m3u8" })
            File.WriteAllText(Path.Combine(directory.Path, name), "#EXTM3U\n");

        IReadOnlyList<PartFileObservation> observed = PartPlaylistScan.Observe(directory.Path);

        Assert.Equal([1, 2, 10], observed.Select(file => file.PartNumber));
        Assert.Equal(Path.Combine(directory.Path, "p010.m3u8"), observed[2].Path);
    }

    [Fact]
    public void A_missing_directory_observes_nothing()
    {
        using var directory = new TempDirectory();

        Assert.Empty(PartPlaylistScan.Observe(Path.Combine(directory.Path, "missing")));
    }

    [Fact]
    public void Observation_carries_length_and_utc_last_write_ticks()
    {
        using var directory = new TempDirectory();
        string path = Path.Combine(directory.Path, "p001.m3u8");
        File.WriteAllText(path, "12345");
        var written = new DateTime(2026, 11, 10, 18, 30, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, written);

        PartFileObservation file = Assert.Single(PartPlaylistScan.Observe(directory.Path));

        Assert.Equal(new PartFileObservation(1, path, 5, written.Ticks), file);
    }

    [Fact]
    public void Invalid_names_are_skipped_silently_without_a_logger()
    {
        using var directory = WithInvalidPlaylists();

        PartFileObservation file = Assert.Single(PartPlaylistScan.Observe(directory.Path));

        Assert.Equal(1, file.PartNumber);
    }

    [Fact]
    public void Invalid_names_and_part_zero_are_logged_as_warnings_with_a_logger()
    {
        using var directory = WithInvalidPlaylists();
        var logger = new FakeLogger();

        PartFileObservation file = Assert.Single(PartPlaylistScan.Observe(directory.Path, logger));

        Assert.Equal(1, file.PartNumber);
        IReadOnlyList<FakeLogRecord> warnings = logger.Collector.GetSnapshot();
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, record => Assert.Equal(LogLevel.Warning, record.Level));
        Assert.Contains(warnings, record =>
            record.Message.Contains("p01.m3u8", StringComparison.Ordinal)
            && record.Message.Contains("p001.m3u8 through p999.m3u8", StringComparison.Ordinal));
        Assert.Contains(warnings, record =>
            record.Message.Contains("p000.m3u8", StringComparison.Ordinal)
            && record.Message.Contains("start at 1", StringComparison.Ordinal));
    }

    private static TempDirectory WithInvalidPlaylists()
    {
        var directory = new TempDirectory();
        foreach (string name in new[] { "p001.m3u8", "p01.m3u8", "p000.m3u8" })
            File.WriteAllText(Path.Combine(directory.Path, name), "#EXTM3U\n");
        return directory;
    }
}
