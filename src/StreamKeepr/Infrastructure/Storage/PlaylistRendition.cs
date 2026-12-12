namespace StreamKeepr.Infrastructure.Storage;

/// <summary>Which of a session's playlists a request wants (ADR-0023).</summary>
public enum PlaylistRendition
{
    /// <summary>The recorded media: video and audio together.</summary>
    Media,

    /// <summary>The best-effort audio-only rendition stored beside the media.</summary>
    AudioOnly,
}
