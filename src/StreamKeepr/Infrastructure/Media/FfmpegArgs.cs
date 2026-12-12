using System.Globalization;

namespace StreamKeepr.Infrastructure.Media;

/// <summary>
/// Builds the FFmpeg command line for one fMP4 HLS part and its audio-only rendition
/// (ADR-0023). FFmpeg runs with the session folder as its working directory, so every output
/// path is relative to it: that keeps the tee muxer's escaping rules away from configured paths.
/// </summary>
public static class FfmpegArgs
{
    public static IReadOnlyList<string> ForPart(int part, int segmentSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(part, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(part, 999);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(segmentSeconds);

        // The tee muxer writes both outputs from the same copied packets, so the rendition
        // shares the media's timestamps. The media output keeps the default onfail=abort; the
        // audio-only output selects the audio stream and is dropped on any failure (no audio
        // stream, an unwritable folder, a full disk) while the media carries on.
        string media = $"[{HlsOptions(part, segmentSeconds, folder: null)}]{PartFiles.Playlist(part)}";
        string audioOnly =
            $"[select=a:onfail=ignore:{HlsOptions(part, segmentSeconds, PartFiles.AudioFolder)}]"
            + $"{PartFiles.AudioFolder}/{PartFiles.Playlist(part)}";

        return
        [
            "-hide_banner", "-loglevel", "warning", "-nostats",
            "-progress", "pipe:1", "-stats_period", "5",
            "-fflags", "+genpts+discardcorrupt",
            "-i", "pipe:0",
            "-map", "0:v", "-map", "0:a?",
            "-c", "copy",
            "-bsf:a", "aac_adtstoasc",
            "-f", "tee",
            $"{media}|{audioOnly}",
        ];
    }

    /// <summary>
    /// One HLS output's tee options. The init name is relative to its playlist; the segment
    /// pattern is relative to the working directory, so it carries the folder.
    /// </summary>
    private static string HlsOptions(int part, int segmentSeconds, string? folder)
    {
        string segments = folder is null
            ? PartFiles.SegmentPattern(part)
            : $"{folder}/{PartFiles.SegmentPattern(part)}";

        return string.Join(
            ':',
            "f=hls",
            "hls_segment_type=fmp4",
            "hls_time=" + segmentSeconds.ToString(CultureInfo.InvariantCulture),
            "hls_list_size=0",
            "hls_playlist_type=event",
            "hls_flags=+temp_file+independent_segments+program_date_time",
            "hls_fmp4_init_filename=" + PartFiles.Init(part),
            "hls_segment_filename=" + segments);
    }
}
