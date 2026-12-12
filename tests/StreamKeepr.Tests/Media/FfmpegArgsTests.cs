using StreamKeepr.Infrastructure.Media;

namespace StreamKeepr.Tests.Media;

public sealed class FfmpegArgsTests
{
    private const string HlsOptions =
        "f=hls:hls_segment_type=fmp4:hls_time=6:hls_list_size=0:hls_playlist_type=event"
        + ":hls_flags=+temp_file+independent_segments+program_date_time"
        + ":hls_fmp4_init_filename=init_007.mp4";

    [Fact]
    public void ForPart_matches_the_recorder_contract()
    {
        IReadOnlyList<string> args = FfmpegArgs.ForPart(7, 6);

        string[] expected =
        [
            "-hide_banner", "-loglevel", "warning", "-nostats",
            "-progress", "pipe:1", "-stats_period", "5",
            "-fflags", "+genpts+discardcorrupt",
            "-i", "pipe:0",
            "-map", "0:v", "-map", "0:a?",
            "-c", "copy",
            "-bsf:a", "aac_adtstoasc",
            "-f", "tee",
            $"[{HlsOptions}:hls_segment_filename=p007_%05d.m4s]p007.m3u8"
                + $"|[select=a:onfail=ignore:{HlsOptions}:hls_segment_filename=audio/p007_%05d.m4s]audio/p007.m3u8",
        ];

        Assert.Equal(expected, args);
    }

    [Fact]
    public void ForPart_never_lets_the_audio_only_output_stop_the_recording()
    {
        string tee = FfmpegArgs.ForPart(1, 6)[^1];
        string[] outputs = tee.Split('|');

        Assert.Equal(2, outputs.Length);
        Assert.DoesNotContain("onfail", outputs[0], StringComparison.Ordinal);
        Assert.StartsWith("[select=a:onfail=ignore:", outputs[1], StringComparison.Ordinal);
        Assert.EndsWith($"]{PartFiles.AudioFolder}/p001.m3u8", outputs[1], StringComparison.Ordinal);
    }

    [Fact]
    public void ForPart_always_includes_the_aac_bitstream_filter()
    {
        IReadOnlyList<string> args = FfmpegArgs.ForPart(1, 2);

        int index = args.ToList().IndexOf("-bsf:a");
        Assert.True(index >= 0, "-bsf:a must always be present");
        Assert.Equal("aac_adtstoasc", args[index + 1]);
        Assert.Contains("-c", args);
        Assert.Equal("copy", args[args.ToList().IndexOf("-c") + 1]);
    }

    [Fact]
    public void ForPart_uses_invariant_segment_seconds()
    {
        string tee = FfmpegArgs.ForPart(1, 10)[^1];

        Assert.Equal(2, tee.Split(":hls_time=10:").Length - 1);
    }
}
