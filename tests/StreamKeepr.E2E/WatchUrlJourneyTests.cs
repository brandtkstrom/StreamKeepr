using Microsoft.Playwright;
using static StreamKeepr.E2E.LibraryJourneyTests;

namespace StreamKeepr.E2E;

/// <summary>
/// The canonical watch address and the redirect from the older one. These sit in the request
/// pipeline ahead of routing, so only a real navigation proves they still work: the unit tests
/// cover the parsing and the middleware, not a browser following a shared link.
/// </summary>
[Collection(MockAppCollection.Name)]
[CaptureFailure]
[Trait("Category", "E2E")]
public sealed class WatchUrlJourneyTests(MockAppFixture app)
{
    [Fact]
    public async Task A_shared_two_segment_link_opens_the_recording_it_names()
    {
        await using Journey session = await OpenAsync(app);
        IPage page = session.Page;
        string recordingId = await FirstSavedRecordingIdAsync(page);
        string canonical = await CanonicalPathAsync(session, recordingId);

        await session.GotoAsync($"{app.BaseUrl}{canonical}", JourneyReady.Shell);

        // The player names the recording, so this proves the address resolved to the intended one
        // rather than merely resolving to something.
        await session.WaitForRecordingAsync(recordingId);
        Assert.Equal(canonical, new Uri(page.Url).AbsolutePath);
    }

    [Fact]
    public async Task A_legacy_id_link_lands_on_the_two_segment_address()
    {
        await using Journey session = await OpenAsync(app);
        IPage page = session.Page;
        string recordingId = await FirstSavedRecordingIdAsync(page);

        // The legacy form sends the browser to the canonical one; the address bar must show it.
        await session.GotoAsync($"{app.BaseUrl}/r/{recordingId}", JourneyReady.Shell);
        await session.WaitForRecordingAsync(recordingId);

        string path = new Uri(page.Url).AbsolutePath;
        Assert.StartsWith("/r/", path, StringComparison.Ordinal);
        Assert.EndsWith($"/{Journey.BroadcastId(recordingId)}", path, StringComparison.Ordinal);
        Assert.DoesNotContain(recordingId, path, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_two_segment_link_with_the_wrong_channel_still_plays_the_recording()
    {
        await using Journey session = await OpenAsync(app);
        IPage page = session.Page;
        string recordingId = await FirstSavedRecordingIdAsync(page);

        // The broadcast names the session; the channel segment is a hint, not the key.
        await session.GotoAsync(
            $"{app.BaseUrl}/r/not_the_channel/{Journey.BroadcastId(recordingId)}",
            JourneyReady.Shell);

        await session.WaitForRecordingAsync(recordingId);
    }

    /// <summary>The record id a row carries, so no address shape has to be assumed.</summary>
    private static async Task<string> FirstSavedRecordingIdAsync(IPage page)
    {
        ILocator saved = await LibraryHooks.RowAsync(page, LibraryHooks.SavedRow);
        return (await saved.Nth(0).GetAttributeAsync("data-recording-id"))!;
    }

    /// <summary>The canonical path a recording resolves to, learned from the redirect itself.</summary>
    private async Task<string> CanonicalPathAsync(Journey session, string recordingId)
    {
        await session.GotoAsync($"{app.BaseUrl}/r/{recordingId}", JourneyReady.Shell);
        await session.WaitForRecordingAsync(recordingId);
        return new Uri(session.Page.Url).AbsolutePath;
    }
}
