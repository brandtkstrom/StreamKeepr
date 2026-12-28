using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Ui;

/// <summary>One streamer group in the library, projected from the recording index.</summary>
public sealed record StreamerView(
    string Login,
    string DisplayName,
    string? AvatarUrl,
    bool IsRecording,
    bool IsPaused,
    bool IsWatched,
    int RecordingCount,
    DateTimeOffset? LastRecordedAt);

/// <summary>The four library states. Reconnecting is a recording without an active job.</summary>
public enum RecordingState
{
    Recording,
    Reconnecting,
    Partial,
    Saved,
}

/// <summary>The one map from a library state to its glossary meaning and its markup hook.</summary>
public static class RecordingStates
{
    /// <summary>An open session: still being written (Recording, or Reconnecting after its recorder stopped).</summary>
    public static bool IsOpen(this RecordingState state) =>
        state is RecordingState.Recording or RecordingState.Reconnecting;

    /// <summary>The <c>data-state</c> word on drawer rows and Home cards.</summary>
    public static string Hook(this RecordingState state) => state switch
    {
        RecordingState.Recording => "rec",
        RecordingState.Reconnecting => "reconnecting",
        RecordingState.Partial => "partial",
        _ => "saved",
    };
}

/// <summary>One library row, projected from a session summary and live DVR status.</summary>
public sealed record RecordingView(
    string Id,
    string StreamerLogin,
    string Title,
    string? Category,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    double DurationSec,
    RecordingState State,
    int SegmentCount,
    int PartCount,
    long? SizeBytes,
    string? ThumbnailUrl,
    string PlaylistUrl,
    double? ResumeSec,
    IReadOnlyList<Chapter> Chapters,
    bool HasChat = false,
    DateTimeOffset? ExpiresAt = null,
    bool IsKept = false,
    bool IsKeptByChannel = false,
    /// <summary>The broadcast's Twitch stream id, the second segment of its watch URL.</summary>
    string StreamId = "",
    /// <summary>Seen by the viewer this page belongs to (ADR-0025).</summary>
    bool IsSeen = false)
{
    /// <summary>
    /// The canonical watch URL, or <c>null</c> when this row has no stream id to address it by.
    /// </summary>
    public string? WatchPath =>
        string.IsNullOrWhiteSpace(StreamId) ? null : WatchUrl.For(StreamerLogin, StreamId);

    /// <summary>
    /// The address this recording is linked under: the canonical watch URL, or the older record-id
    /// address for a recording that predates the stream id column. Every listed recording is
    /// addressable, so a selection never falls back to a page that is about nothing.
    /// </summary>
    public string AddressPath => WatchPath ?? WatchUrl.ByRecordingId(Id);
}

/// <summary>
/// What follows a recording when it ends: the recording up next, or, when the channel has nothing
/// newer and unseen, up to three suggestions. Never both.
/// </summary>
public sealed record UpNextView(RecordingView? Next, IReadOnlyList<RecordingView> Suggestions);

/// <summary>Free and total bytes for the recordings volume.</summary>
public sealed record StorageView(long FreeBytes, long TotalBytes);

/// <summary>Library query keys. Missing or invalid values fall back to the documented defaults.</summary>
public sealed record LibraryQuery(string? State = null, string? Search = null, string Sort = "newest");

/// <summary>
/// Scoped public-read projection of the recording library. Components call this instead of
/// reading <see cref="RecordingLibrary"/> or <see cref="Infrastructure.Runtime.DvrStatus"/>.
/// </summary>
public interface ILibraryView : IDisposable
{
    event Action? Changed;

    /// <summary>True after startup recovery has loaded every session.</summary>
    bool IsLoaded { get; }

    IReadOnlyList<StreamerView> Streamers(LibraryQuery query);

    IReadOnlyList<RecordingView> Recordings(string streamerLogin, LibraryQuery query);

    /// <summary>
    /// Every streamer's recordings that match <paramref name="query"/>, in one list ordered by
    /// its sort (newest first by default, ties by id). The Home rows read their sets from here.
    /// </summary>
    IReadOnlyList<RecordingView> AllRecordings(LibraryQuery query);

    /// <summary>The recording with this record id, or <c>null</c>.</summary>
    RecordingView? Find(string id);

    /// <summary>
    /// The recording of one broadcast, by its Twitch stream id: what a watch URL addresses. The
    /// channel in the URL is not consulted, so a mismatched one still resolves and can be
    /// corrected to the canonical path rather than becoming a dead end.
    /// </summary>
    RecordingView? FindByStreamId(string streamId);

    /// <summary>
    /// What follows this recording for the page's viewer: the unseen recording on the same channel
    /// with the earliest later start, open or complete; otherwise unseen recordings from any
    /// channel, those with a resume position first, newest first. Search, filter and sort never
    /// apply.
    /// </summary>
    UpNextView UpNext(string recordingId);

    StorageView Storage { get; }
}
