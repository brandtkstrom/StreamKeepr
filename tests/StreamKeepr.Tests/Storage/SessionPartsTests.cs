using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Storage;

public sealed class SessionPartsTests
{
    private static readonly string Init = "init.mp4";

    [Fact]
    public async Task A_part_with_segments_is_healthy_and_carries_its_parse()
    {
        using var directory = new TempDirectory();
        File.WriteAllText(
            Path.Combine(directory.Path, "p001.m3u8"),
            PlaylistTestData.LivePlaylist(4, Init, PlaylistTestData.Segment("s1.m4s", "2026-11-10T18:30:00Z", 4)));

        var read = await SessionParts.ReadAsync(directory.Path, FilePartPlaylistSource.Instance, new FakeLogger(), CancellationToken.None);

        PartRead part = Assert.Single(read.Parts);
        Assert.Equal(PartHealth.Healthy, part.Health);
        Assert.Equal(1, part.PartNumber);
        Assert.True(part.Parsed.HasSegments);
        Assert.Contains("s1.m4s", part.Text);
    }

    [Fact]
    public async Task A_whole_playlist_without_segments_is_empty_rather_than_malformed()
    {
        using var directory = new TempDirectory();
        File.WriteAllText(Path.Combine(directory.Path, "p001.m3u8"), "#EXTM3U\n#EXT-X-VERSION:7\n");

        var read = await SessionParts.ReadAsync(directory.Path, FilePartPlaylistSource.Instance, new FakeLogger(), CancellationToken.None);

        Assert.Equal(PartHealth.Empty, Assert.Single(read.Parts).Health);
    }

    [Fact]
    public async Task A_playlist_that_is_still_being_written_is_malformed()
    {
        using var directory = new TempDirectory();
        // FFmpeg renames a part into place only when whole, so a missing trailing line feed
        // means a partial write or foreign content: the live index must not adopt it.
        File.WriteAllText(
            Path.Combine(directory.Path, "p001.m3u8"),
            PlaylistTestData.LivePlaylist(
                4,
                Init,
                PlaylistTestData.Segment("s1.m4s", "2026-11-10T18:30:00Z", 4),
                PlaylistTestData.Segment("s2.m4s", "2026-11-10T18:30:04Z", 4))[..^1]);

        var read = await SessionParts.ReadAsync(directory.Path, FilePartPlaylistSource.Instance, new FakeLogger(), CancellationToken.None);

        PartRead part = Assert.Single(read.Parts);
        Assert.Equal(PartHealth.Malformed, part.Health);
        // The parse survives a partial write: the unfinished trailing line is dropped, and
        // recovery still sees that one segment line was complete before the recording stopped.
        Assert.True(part.Parsed.HasSegments);
    }

    [Fact]
    public async Task A_part_that_cannot_be_read_is_unreadable()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var directory = new TempDirectory();
        string path = Path.Combine(directory.Path, "p001.m3u8");
        File.WriteAllText(
            path,
            PlaylistTestData.LivePlaylist(4, Init, PlaylistTestData.Segment("s1.m4s", "2026-11-10T18:30:00Z", 4)));
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            var read = await SessionParts.ReadAsync(directory.Path, FilePartPlaylistSource.Instance, new FakeLogger(), CancellationToken.None);

            PartRead part = Assert.Single(read.Parts);
            Assert.Equal(PartHealth.Unreadable, part.Health);
            Assert.True(part.Unreadable);
            Assert.IsType<UnauthorizedAccessException>(part.Failure);
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void A_changed_length_or_last_write_is_a_different_part()
    {
        var read = new PartFileObservation(1, "p001.m3u8", 40, 100);

        Assert.True(read.Matches(new PartFileObservation(1, "p001.m3u8", 40, 100)));
        Assert.False(read.Matches(new PartFileObservation(1, "p001.m3u8", 41, 100)));
        Assert.False(read.Matches(new PartFileObservation(1, "p001.m3u8", 40, 101)));
        Assert.False(read.Matches(new PartFileObservation(2, "p002.m3u8", 40, 100)));
    }

    [Fact]
    public void Asking_a_part_for_what_its_verdict_says_it_lacks_throws()
    {
        var observation = new PartFileObservation(1, "p001.m3u8", 40, 100);
        var unreadable = new PartRead(
            observation, PartHealth.Unreadable, content: null, parsed: null, new IOException("gone"));
        var healthy = new PartRead(
            observation, PartHealth.Healthy, "#EXTM3U\n", new ParsedPart(1, [], 4));

        Assert.Throws<InvalidOperationException>(() => unreadable.Text);
        Assert.Throws<InvalidOperationException>(() => unreadable.Parsed);
        Assert.Throws<InvalidOperationException>(() => healthy.Failure);
        Assert.Contains("Unreadable", Assert.Throws<InvalidOperationException>(() => unreadable.Text).Message);
        Assert.Contains("Part 1", Assert.Throws<InvalidOperationException>(() => healthy.Failure).Message);
    }

    [Fact]
    public async Task A_missing_folder_reads_no_parts()
    {
        using var directory = new TempDirectory();

        var read = await SessionParts.ReadAsync(
            Path.Combine(directory.Path, "missing"), FilePartPlaylistSource.Instance, new FakeLogger(), CancellationToken.None);

        Assert.Empty(read.Parts);
    }
}
