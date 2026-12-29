using System.Security.Claims;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

public sealed class CurrentViewerTests
{
    // Resuming a page whose circuit the server let go makes a new service, settled from whoever is
    // signed in by then, and only afterwards restores what the page had.
    [Theory]
    [InlineData("1001", "2002")]
    [InlineData("1001", null)]
    [InlineData(null, "2002")]
    public void A_resumed_page_keeps_the_viewer_it_was_opened_as(string? openedAs, string? resumedAs)
    {
        var opened = new CurrentViewer(new TestViewingStore());
        opened.Settle(User(openedAs));

        var resumed = new CurrentViewer(new TestViewingStore());
        resumed.Settle(User(resumedAs));
        resumed.PersistedKey = opened.PersistedKey;

        Assert.Equal(openedAs is null ? Viewer.SignedOut : Viewer.Person(openedAs), resumed.Value);
    }

    [Fact]
    public void Nothing_restored_leaves_the_settled_viewer()
    {
        var viewer = new CurrentViewer(new TestViewingStore());
        viewer.Settle(User("1001"));
        viewer.PersistedKey = null;

        Assert.Equal(Viewer.Person("1001"), viewer.Value);
    }

    [Fact]
    public void Changing_the_viewer_after_its_state_was_read_fails_loudly()
    {
        var viewer = new CurrentViewer(new TestViewingStore());
        viewer.Settle(User("1001"));
        _ = viewer.Value;

        Assert.Throws<InvalidOperationException>(() => viewer.PersistedKey = "2002");
    }

    private static ClaimsPrincipal User(string? id) => new(id is null
        ? new ClaimsIdentity()
        : new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], "test"));
}
