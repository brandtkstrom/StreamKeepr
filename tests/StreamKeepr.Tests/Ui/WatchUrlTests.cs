using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

/// <summary>
/// The address contract from <c>docs/plans/watch-url.md</c>: the path names the broadcast, not the
/// record, so it is stable across a change of record identity.
/// </summary>
public sealed class WatchUrlTests
{
    [Theory]
    [InlineData("nightjar_tv", "431290118", "/r/nightjar_tv/431290118")]
    [InlineData("ann", "1", "/r/ann/1")]
    public void A_recording_is_addressed_by_its_channel_and_stream_id(
        string channel,
        string streamId,
        string expected) =>
        Assert.Equal(expected, WatchUrl.For(channel, streamId));

    [Fact]
    public void The_channel_segment_is_escaped_so_a_login_cannot_add_a_path_segment()
    {
        Assert.Equal("/r/a%2Fb/1", WatchUrl.For("a/b", "1"));
    }

    [Theory]
    [InlineData("/r/nightjar_tv/431290118", "nightjar_tv", "431290118")]
    [InlineData("/r/ann/1", "ann", "1")]
    [InlineData("/r/a%2Fb/1", "a/b", "1")]
    public void The_two_segment_form_reads_back_to_what_it_was_made_from(
        string path,
        string channel,
        string streamId)
    {
        Assert.True(WatchUrl.TryParse(path, out string? parsedChannel, out string? parsedStreamId));
        Assert.Equal(channel, parsedChannel);
        Assert.Equal(streamId, parsedStreamId);
    }

    [Theory]
    // The older single-segment address is not part of the contract, so it does not parse as one.
    [InlineData("/r/r1")]
    [InlineData("/r/nightjar_tv/431290118/extra")]
    [InlineData("/r//431290118")]
    [InlineData("/r/nightjar_tv/")]
    // A stream id that is not a Twitch stream id never addresses a recording.
    [InlineData("/r/nightjar_tv/abc")]
    [InlineData("/library/nightjar_tv/431290118")]
    [InlineData("/")]
    [InlineData("")]
    [InlineData(null)]
    public void Anything_else_is_not_a_watch_address(string? path)
    {
        Assert.False(WatchUrl.TryParse(path, out string? channel, out string? streamId));
        Assert.Null(channel);
        Assert.Null(streamId);
    }

    [Fact]
    public void Both_parts_are_required_to_build_one()
    {
        Assert.Throws<ArgumentException>(() => WatchUrl.For("", "1"));
        Assert.Throws<ArgumentException>(() => WatchUrl.For("ann", " "));
    }

    [Theory]
    // One login has one address, whatever casing a caller happens to hold.
    [InlineData("NIGHTJAR_TV", "1", "/r/nightjar_tv/1")]
    [InlineData("NightJar_Tv", "1", "/r/nightjar_tv/1")]
    public void The_channel_is_lowercased_so_one_login_has_one_address(
        string channel,
        string streamId,
        string expected) =>
        Assert.Equal(expected, WatchUrl.For(channel, streamId));

    [Fact]
    public void The_older_address_is_built_from_the_record_id()
    {
        Assert.Equal("/r/r1", WatchUrl.ByRecordingId("r1"));
        Assert.Equal("/r/a%20b", WatchUrl.ByRecordingId("a b"));
        Assert.Throws<ArgumentException>(() => WatchUrl.ByRecordingId(" "));
    }

    [Theory]
    [InlineData("/r/abc", "abc")]
    [InlineData("/r/a%20b", "a b")]
    [InlineData("http://localhost/r/abc", "abc")]
    [InlineData("http://localhost/r/abc?q=chef#t", "abc")]
    public void The_older_form_is_read_as_a_record_id(string uri, string expected)
    {
        Assert.True(WatchUrl.TryAddress(uri, out string? recordingId, out string? streamId));
        Assert.Equal(expected, recordingId);
        Assert.Null(streamId);
    }

    [Theory]
    [InlineData("/r/nightjar_tv/431290118")]
    [InlineData("http://localhost/r/nightjar_tv/431290118?autoplay=1")]
    public void The_canonical_form_is_read_as_a_stream_id(string uri)
    {
        Assert.True(WatchUrl.TryAddress(uri, out string? recordingId, out string? streamId));
        Assert.Equal("431290118", streamId);
        Assert.Null(recordingId);
    }

    [Theory]
    [InlineData("http://localhost/")]
    [InlineData("http://localhost/r/")]
    [InlineData("http://localhost/r/abc/extra")]
    [InlineData("http://localhost/r/nightjar_tv/431290118/extra")]
    [InlineData("http://localhost/settings")]
    [InlineData("http://localhost/rr/abc")]
    [InlineData(null)]
    public void Neither_shape_reads_a_uri_that_addresses_no_recording(string? uri)
    {
        Assert.False(WatchUrl.TryAddress(uri, out string? recordingId, out string? streamId));
        Assert.Null(recordingId);
        Assert.Null(streamId);
    }
}
