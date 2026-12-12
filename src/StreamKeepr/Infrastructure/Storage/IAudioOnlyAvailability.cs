namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// Whether a recording offers audio-only mode (GLOSSARY: "Audio-only mode"; ADR-0023). Answered
/// when the player opens or updates a recording, never stored: a Complete session offers it when
/// it has an audio-only index, a Recording session while it has a published audio-only body.
/// </summary>
public interface IAudioOnlyAvailability
{
    /// <summary>The audio-only playlist URL, or null when the recording does not offer the mode.</summary>
    string? AudioOnlyPlaylistUrl(string channel, string recordingId);
}
