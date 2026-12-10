using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Storage;

public sealed class SessionScopeTests
{
    private const string Channel = "streamer";
    private const string SessionId = "20261110T163000Z_123456789";
    private static readonly DateTimeOffset StartedAt = new(2026, 11, 10, 16, 30, 0, TimeSpan.Zero);

    [Fact]
    public void TryCreate_resolves_the_canonical_folder_and_keeps_the_address()
    {
        using var root = new TempDirectory();
        string messyRoot = Path.Combine(root.Path, "nested", "..") + Path.DirectorySeparatorChar;

        Assert.True(SessionScope.TryCreate(messyRoot, Channel, SessionId, out SessionScope? scope));

        Assert.NotNull(scope);
        Assert.Equal(Channel, scope.Channel);
        Assert.Equal(SessionId, scope.Id);
        Assert.Equal(Path.Combine(root.Path, Channel, SessionId), scope.Folder);
        Assert.False(Path.EndsInDirectorySeparator(scope.Folder));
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
    public void TryCreate_rejects_an_unsafe_address_without_throwing(string? channel, string? id)
    {
        using var root = new TempDirectory();

        Assert.False(SessionScope.TryCreate(root.Path, channel, id, out SessionScope? scope));
        Assert.Null(scope);
    }

    [Fact]
    public void TryCreate_rejects_an_empty_root_without_throwing()
    {
        Assert.False(SessionScope.TryCreate("", Channel, SessionId, out SessionScope? scope));
        Assert.Null(scope);
    }

    [Fact]
    public void Two_addresses_for_one_session_are_one_identity()
    {
        using var root = new TempDirectory();
        string messyRoot = Path.Combine(root.Path, "nested", "..") + Path.DirectorySeparatorChar;
        var session = Session.For(
            new LiveStream("123456789", "A stream", "Just Chatting", StartedAt, null), Channel, messyRoot);

        Assert.True(SessionScope.TryCreate(root.Path, Channel, SessionId, out SessionScope? resolved));

        // Equal scopes are what make the folder a reliable lock key: the recorder's scope and the
        // one an address resolves to must agree even when the configured root is not canonical.
        Assert.Equal(SessionScope.For(session), resolved);
        Assert.Equal(Path.Combine(root.Path, Channel, SessionId), resolved.Folder);
        Assert.Equal(resolved.Folder, SessionScope.For(session).Folder);
    }
}
