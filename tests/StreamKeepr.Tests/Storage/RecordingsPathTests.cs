using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Storage;

public sealed class RecordingsPathTests
{
    private const string Channel = "streamer";
    private const string SessionId = "20261110T163000Z_123456789";

    [Fact]
    public void TryResolve_returns_the_full_path_of_segments_inside_the_root()
    {
        using var root = new TempDirectory();

        Assert.True(RecordingsPath.TryResolve(root.Path, [Channel, SessionId, "p001.m3u8"], out string candidate));

        Assert.Equal(Path.Combine(root.Path, Channel, SessionId, "p001.m3u8"), candidate);
    }

    [Fact]
    public void TryResolve_rejects_dot_dot_traversal_out_of_the_root()
    {
        using var root = new TempDirectory();

        Assert.False(RecordingsPath.TryResolve(root.Path, ["..", "outside.m3u8"], out string candidate));
        Assert.Equal("", candidate);
    }

    [Fact]
    public void TryResolve_rejects_a_sibling_directory_that_shares_the_root_prefix()
    {
        using var root = new TempDirectory();
        string sibling = Path.GetFileName(root.Path) + "-sibling";

        Assert.False(RecordingsPath.TryResolve(root.Path, ["..", sibling, "p001.m3u8"], out _));
    }

    [Fact]
    public void TryResolve_rejects_the_root_itself()
    {
        using var root = new TempDirectory();

        Assert.False(RecordingsPath.TryResolve(root.Path, [Channel, ".."], out _));
    }

    [Fact]
    public void TryResolve_returns_false_for_a_malformed_path_instead_of_throwing()
    {
        using var root = new TempDirectory();

        Assert.False(RecordingsPath.TryResolve(root.Path, [Channel, "bad\0name"], out string candidate));
        Assert.Equal("", candidate);
    }

    [Fact]
    public void TryResolveSession_returns_the_normalized_session_folder()
    {
        using var root = new TempDirectory();
        string messyRoot = Path.Combine(root.Path, "nested", "..") + Path.DirectorySeparatorChar;

        Assert.True(RecordingsPath.TryResolveSession(messyRoot, Channel, SessionId, out string directory));

        Assert.Equal(Path.Combine(root.Path, Channel, SessionId), directory);
        Assert.False(Path.EndsInDirectorySeparator(directory));
    }

    [Theory]
    [InlineData(null, SessionId)]
    [InlineData("", SessionId)]
    [InlineData(Channel, null)]
    [InlineData(Channel, "")]
    [InlineData("Not A Login", SessionId)]
    [InlineData("..", SessionId)]
    [InlineData(Channel, "not-a-session")]
    [InlineData(Channel, "../" + SessionId)]
    public void TryResolveSession_rejects_invalid_segments_without_throwing(string? channel, string? id)
    {
        using var root = new TempDirectory();

        Assert.False(RecordingsPath.TryResolveSession(root.Path, channel, id, out string directory));
        Assert.Equal("", directory);
    }

    [Fact]
    public void TryResolveSession_rejects_an_empty_root_without_throwing()
    {
        Assert.False(RecordingsPath.TryResolveSession("", Channel, SessionId, out string directory));
        Assert.Equal("", directory);
    }
}
