using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Ui;

/// <summary>Offers audio-only mode for the recording ids in <see cref="Offered"/>.</summary>
internal sealed class TestAudioOnlyAvailability : IAudioOnlyAvailability
{
    public HashSet<string> Offered { get; } = new(StringComparer.Ordinal);

    public string? AudioOnlyPlaylistUrl(string channel, string recordingId) =>
        Offered.Contains(recordingId) ? $"/media/{channel}/{recordingId}/audio/index.m3u8" : null;
}
