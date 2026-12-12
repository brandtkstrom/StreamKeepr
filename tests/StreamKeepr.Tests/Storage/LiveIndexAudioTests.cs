using StreamKeepr.Infrastructure.Storage;
using static StreamKeepr.Tests.Storage.PlaylistTestData;

namespace StreamKeepr.Tests.Storage;

/// <summary>
/// The audio-only rendition's live index (ADR-0023): built beside the media's, offered only while
/// every media part with segments has its rendition, and never able to hold the media back.
/// </summary>
public sealed class LiveIndexAudioTests
{
    private static readonly string[] First = Segment("p001_00001.m4s", "2026-11-10T18:30:00Z", 6);
    private static readonly string[] Second = Segment("p002_00001.m4s", "2026-11-10T18:30:06Z", 6);

    [Fact]
    public async Task Refresh_publishes_the_audio_only_body_beside_the_media()
    {
        using var context = new SessionStoreTestContext();
        context.WriteLivePart(1, First);
        context.WriteLiveAudioPart(1, First);
        await OpenAndLoadAsync(context);
        LiveIndex index = LiveIndexTests.NewIndex(context);

        await index.RefreshAllAsync(CancellationToken.None);

        var live = Assert.IsType<LiveIndexLookup.Live>(
            index.Lookup(context.Session.Channel, context.Session.Id, PlaylistRendition.AudioOnly));
        string expected = PlaylistStitcher.Stitch(
            [new PartPlaylist(1, await File.ReadAllTextAsync(context.AudioPartPath(1)))],
            context.Store.MinTargetDuration,
            final: false);
        Assert.Equal(expected, live.Snapshot.Body);
        Assert.NotSame(index.Find(context.Session.Id), live.Snapshot);
    }

    [Fact]
    public async Task A_session_without_the_rendition_does_not_offer_it_and_its_media_still_serves()
    {
        using var context = new SessionStoreTestContext();
        context.WriteLivePart(1, First);
        await OpenAndLoadAsync(context);
        LiveIndex index = LiveIndexTests.NewIndex(context);

        await index.RefreshAllAsync(CancellationToken.None);

        Assert.IsType<LiveIndexLookup.NotFound>(
            index.Lookup(context.Session.Channel, context.Session.Id, PlaylistRendition.AudioOnly));
        Assert.IsType<LiveIndexLookup.Live>(
            index.Lookup(context.Session.Channel, context.Session.Id));
    }

    [Fact]
    public async Task A_media_part_without_its_rendition_keeps_the_last_audio_only_body()
    {
        using var context = new SessionStoreTestContext();
        context.WriteLivePart(1, First);
        context.WriteLiveAudioPart(1, First);
        await OpenAndLoadAsync(context);
        LiveIndex index = LiveIndexTests.NewIndex(context);
        await index.RefreshAllAsync(CancellationToken.None);
        var before = Assert.IsType<LiveIndexLookup.Live>(
            index.Lookup(context.Session.Channel, context.Session.Id, PlaylistRendition.AudioOnly));

        // The media's new part has segments before its rendition does.
        context.WriteLivePart(2, Second);
        await index.RefreshAllAsync(CancellationToken.None);

        var after = Assert.IsType<LiveIndexLookup.Live>(
            index.Lookup(context.Session.Channel, context.Session.Id, PlaylistRendition.AudioOnly));
        Assert.Same(before.Snapshot, after.Snapshot);
        Assert.Contains("p002_00001.m4s", index.Find(context.Session.Id)!.Body, StringComparison.Ordinal);

        context.WriteLiveAudioPart(2, Second);
        await index.RefreshAllAsync(CancellationToken.None);

        var caughtUp = Assert.IsType<LiveIndexLookup.Live>(
            index.Lookup(context.Session.Channel, context.Session.Id, PlaylistRendition.AudioOnly));
        Assert.Contains("p002_00001.m4s", caughtUp.Snapshot.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_earlier_part_that_never_got_its_rendition_withdraws_the_mode()
    {
        using var context = new SessionStoreTestContext();
        context.WriteLivePart(1, First);
        context.WriteLiveAudioPart(1, First);
        await OpenAndLoadAsync(context);
        LiveIndex index = LiveIndexTests.NewIndex(context);
        await index.RefreshAllAsync(CancellationToken.None);
        context.WriteLivePart(2, Second);
        await index.RefreshAllAsync(CancellationToken.None);

        // Part 2 is no longer the newest and still has no rendition: it never will.
        context.WriteLivePart(3, Segment("p003_00001.m4s", "2026-11-10T18:30:12Z", 6));
        context.WriteLiveAudioPart(3, Segment("p003_00001.m4s", "2026-11-10T18:30:12Z", 6));
        await index.RefreshAllAsync(CancellationToken.None);

        Assert.IsType<LiveIndexLookup.NotFound>(
            index.Lookup(context.Session.Channel, context.Session.Id, PlaylistRendition.AudioOnly));
        Assert.Contains("p003_00001.m4s", index.Find(context.Session.Id)!.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_rendition_never_backs_off_the_media()
    {
        using var context = new SessionStoreTestContext();
        context.WriteLivePart(1, First);
        context.WriteLiveAudioPart(1, First);
        await OpenAndLoadAsync(context);
        var source = new ScriptedPartSource();
        source.ThrowOn(context.AudioPartPath(1), new IOException("disk"));
        LiveIndex index = LiveIndexTests.NewIndex(context, source);

        await index.RefreshAllAsync(CancellationToken.None);
        context.WriteLivePart(1, First, Segment("p001_00002.m4s", "2026-11-10T18:30:06Z", 6));
        await index.RefreshAllAsync(CancellationToken.None);

        Assert.Contains("p001_00002.m4s", index.Find(context.Session.Id)!.Body, StringComparison.Ordinal);
        Assert.IsType<LiveIndexLookup.NotFound>(
            index.Lookup(context.Session.Channel, context.Session.Id, PlaylistRendition.AudioOnly));
    }

    [Fact]
    public async Task A_rendition_part_that_is_not_whole_is_not_offered()
    {
        using var context = new SessionStoreTestContext();
        context.WriteLivePart(1, First);
        context.WriteLiveAudioPart(1, First);
        string audio = await File.ReadAllTextAsync(context.AudioPartPath(1));
        await File.WriteAllTextAsync(context.AudioPartPath(1), audio[..^1]);
        await OpenAndLoadAsync(context);
        LiveIndex index = LiveIndexTests.NewIndex(context);

        await index.RefreshAllAsync(CancellationToken.None);

        Assert.IsType<LiveIndexLookup.NotFound>(
            index.Lookup(context.Session.Channel, context.Session.Id, PlaylistRendition.AudioOnly));
        Assert.IsType<LiveIndexLookup.Live>(
            index.Lookup(context.Session.Channel, context.Session.Id));
    }

    [Fact]
    public async Task A_complete_session_serves_its_audio_only_index_when_it_has_one()
    {
        using var context = new SessionStoreTestContext();
        context.WritePart(1, First);
        context.WriteAudioPart(1, First);
        await OpenAndLoadAsync(context);
        await context.Store.FinalizeAsync(context.Session, CancellationToken.None);
        LiveIndex index = LiveIndexTests.NewIndex(context);

        var served = Assert.IsType<LiveIndexLookup.SessionIndex>(
            index.Lookup(context.Session.Channel, context.Session.Id, PlaylistRendition.AudioOnly));
        Assert.Equal(context.AudioIndexPath, served.Path);

        File.Delete(context.AudioIndexPath);
        Assert.IsType<LiveIndexLookup.NotFound>(
            index.Lookup(context.Session.Channel, context.Session.Id, PlaylistRendition.AudioOnly));
        Assert.IsType<LiveIndexLookup.SessionIndex>(
            index.Lookup(context.Session.Channel, context.Session.Id));
    }

    [Fact]
    public async Task Availability_names_the_audio_only_playlist_only_while_it_is_offered()
    {
        using var context = new SessionStoreTestContext();
        context.WriteLivePart(1, First);
        await OpenAndLoadAsync(context);
        LiveIndex index = LiveIndexTests.NewIndex(context);
        IAudioOnlyAvailability availability = index;
        await index.RefreshAllAsync(CancellationToken.None);

        Assert.Null(availability.AudioOnlyPlaylistUrl(context.Session.Channel, context.Session.Id));

        context.WriteLiveAudioPart(1, First);
        await index.RefreshAllAsync(CancellationToken.None);

        Assert.Equal(
            $"/media/{context.Session.Channel}/{context.Session.Id}/audio/index.m3u8",
            availability.AudioOnlyPlaylistUrl(context.Session.Channel, context.Session.Id));
        Assert.Null(availability.AudioOnlyPlaylistUrl("someone-else", context.Session.Id));
    }

    private static async Task OpenAndLoadAsync(SessionStoreTestContext context)
    {
        await context.Store.OpenAsync(context.Session, context.Live, CancellationToken.None);
        context.Library.MarkLoaded();
    }
}
