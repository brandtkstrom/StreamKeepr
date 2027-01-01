using System.Security.Claims;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Records;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>Administration of finished recordings (backend-for-UI contract §6).</summary>
public interface IRecordingAdmin
{
    /// <summary>Permanently deletes a complete recording and its folder.</summary>
    Task DeleteAsync(string recordingId, ClaimsPrincipal user, CancellationToken ct);

    /// <summary>
    /// Permanently deletes a complete recording and its folder when no export or delete lease holds
    /// it. Returns false, deleting nothing, while held; a later attempt can succeed.
    /// </summary>
    Task<bool> TryDeleteAsync(string recordingId, ClaimsPrincipal user, CancellationToken ct);

    /// <summary>
    /// Marks a session Kept (it never expires) or gives its expiry back. Any session can be
    /// kept, open or complete. Keeping never blocks <see cref="DeleteAsync"/>.
    /// </summary>
    Task SetKeptAsync(string recordingId, bool kept, ClaimsPrincipal user, CancellationToken ct);

    /// <summary>
    /// Adds a custom chapter at <paramref name="positionSeconds"/>, floored to whole seconds, to
    /// an open or complete session. The title is trimmed and must be 1 to
    /// <see cref="CustomChapterInput.MaxTitleLength"/> characters. The recording's library entry
    /// is refreshed, so open views get the chapter without reloading playback. Kept is untouched.
    /// </summary>
    /// <returns>The new chapter as it appears in the recording's chapter list.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The position is negative, not finite, or beyond <see cref="int.MaxValue"/> seconds.</exception>
    /// <exception cref="ArgumentException">The title is blank or too long.</exception>
    Task<Chapter> AddChapterAsync(
        string recordingId, double positionSeconds, string title, ClaimsPrincipal user, CancellationToken ct);

    /// <summary>
    /// Renames a custom chapter (<see cref="Chapter.CustomId"/>) with the same title rules as
    /// <see cref="AddChapterAsync"/>. Automatic chapters cannot be renamed.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The recording has no custom chapter with that id.</exception>
    Task RenameChapterAsync(
        string recordingId, long chapterId, string title, ClaimsPrincipal user, CancellationToken ct);

    /// <summary>Deletes a custom chapter (<see cref="Chapter.CustomId"/>). Automatic chapters cannot be deleted.</summary>
    /// <exception cref="KeyNotFoundException">The recording has no custom chapter with that id.</exception>
    Task DeleteChapterAsync(string recordingId, long chapterId, ClaimsPrincipal user, CancellationToken ct);
}

/// <summary>
/// The delete itself, with no authorization check: for callers that act without a user, such as
/// the retention sweep. A caller that acts for a user goes through <see cref="IRecordingAdmin"/>.
/// </summary>
public interface IRecordingDeleter
{
    /// <summary>
    /// Permanently deletes a complete recording and its folder. Returns false, deleting nothing,
    /// while an export or another delete holds the recording, or when <paramref name="stillEligible"/>
    /// says no; a later attempt can succeed. <paramref name="stillEligible"/> sees the stored
    /// record once the session lock is held, so a change made by another admin action (such as
    /// Keep) after the caller chose the recording is honoured even if the library has not caught up.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The recording is not in the library, or was already deleted.</exception>
    /// <exception cref="InvalidOperationException">The recording is still being captured or cannot be resolved.</exception>
    Task<bool> TryDeleteAsync(
        string recordingId, CancellationToken ct, Func<SessionRecord, bool>? stillEligible = null);
}

/// <summary>
/// Administers one session. A user's delete authorizes, then runs the shared delete core
/// (<see cref="IRecordingDeleter"/>): it checks the export lease, then asks the store to delete the
/// record, which takes the session lock, re-reads the record, and decides whether it may go. Once
/// the store reports it gone, the admin removes the library entry, the folder (best effort), and
/// every viewer's viewing state. Export files live outside the session folder and are kept.
/// </summary>
public sealed class RecordingAdmin(
    RecordingLibrary library,
    SessionStore sessions,
    IViewingStore viewing,
    IExportLeaseRegistry leases,
    IStorageMonitor storage,
    IOptions<StorageOptions> storageOptions,
    ILogger<RecordingAdmin> logger) : IRecordingAdmin, IRecordingDeleter
{
    public async Task SetKeptAsync(
        string recordingId,
        bool kept,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        Authorize(recordingId, user, "keep");
        (_, SessionScope scope) = Locate(recordingId, "kept");

        await sessions.SetKeptAsync(scope, kept, ct).ConfigureAwait(false);
    }

    public async Task<Chapter> AddChapterAsync(
        string recordingId,
        double positionSeconds,
        string title,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        Authorize(recordingId, user, "add chapters to");
        int startSeconds = CustomChapterInput.Position(positionSeconds);
        string trimmed = CustomChapterInput.Title(title);
        (_, SessionScope scope) = Locate(recordingId, "changed");

        CustomChapter added = await sessions
            .AddCustomChapterAsync(scope, startSeconds, trimmed, ct).ConfigureAwait(false);
        return Chapter.Custom(added);
    }

    public async Task RenameChapterAsync(
        string recordingId,
        long chapterId,
        string title,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        Authorize(recordingId, user, "rename chapters of");
        string trimmed = CustomChapterInput.Title(title);
        (_, SessionScope scope) = Locate(recordingId, "changed");

        await sessions.RenameCustomChapterAsync(scope, chapterId, trimmed, ct).ConfigureAwait(false);
    }

    public async Task DeleteChapterAsync(
        string recordingId,
        long chapterId,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        Authorize(recordingId, user, "delete chapters of");
        (_, SessionScope scope) = Locate(recordingId, "changed");

        await sessions.DeleteCustomChapterAsync(scope, chapterId, ct).ConfigureAwait(false);
    }

    public Task<bool> TryDeleteAsync(
        string recordingId,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        Authorize(recordingId, user, "delete");

        // SQLite and the recursive folder delete both block their thread. A user's delete is called
        // from a Blazor circuit, which could not render its busy state until they finished.
        return Task.Run(() => TryDeleteAsync(recordingId, ct));
    }

    public async Task DeleteAsync(
        string recordingId,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        if (!await TryDeleteAsync(recordingId, user, ct).ConfigureAwait(false))
            throw new InvalidOperationException("That recording is being deleted or exported.");
    }

    public async Task<bool> TryDeleteAsync(
        string recordingId, CancellationToken ct, Func<SessionRecord, bool>? stillEligible = null)
    {
        (_, SessionScope scope) = Locate(recordingId, "deleted");

        // The guard closes the check-then-delete race with ExportService.Start: once it is
        // held, no new export can acquire the recording until the folder is gone. It also spans
        // the cleanup below, which is why the session lock is not needed there.
        using IDisposable? delete = leases.TryBeginDelete(recordingId);
        if (delete is null)
            return false;

        SessionDeleteOutcome outcome = await sessions
            .DeleteAsync(scope, stillEligible, ct).ConfigureAwait(false);

        // Every outcome but Deleted means nothing was deleted, so the cleanup below is reachable
        // only through the one member that says it is. A new member cannot fall through to a delete.
        switch (outcome)
        {
            case SessionDeleteOutcome.Deleted:
                break;
            case SessionDeleteOutcome.RefusedByPrecondition:
                return false;
            case SessionDeleteOutcome.NotFound:
                throw new KeyNotFoundException("That recording was already deleted.");
            case SessionDeleteOutcome.ChannelMismatch:
                throw new InvalidOperationException("That recording cannot be deleted.");
            case SessionDeleteOutcome.StillRecording:
                throw new InvalidOperationException("That recording is still being captured.");
            default:
                throw new InvalidOperationException($"Unexpected delete outcome {outcome}.");
        }

        // The record is gone, so this half cannot fail back into a live recording.
        // The library entry goes first so reads return 404 at once, and removing it also drops
        // every viewer's state for it; the folder goes last, because a folder without a record is never read.
        library.Remove(recordingId);
        DeleteFolder(recordingId, scope.Folder);
        await viewing.ForgetAsync(recordingId).ConfigureAwait(false);
        storage.Refresh();
        logger.LogInformation("Deleted recording {RecordingId} from {Directory}.", recordingId, scope.Folder);
        return true;
    }

    /// <summary>The caller must name a recording and be an authenticated admin.</summary>
    private static void Authorize(string recordingId, ClaimsPrincipal user, string verb)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordingId);
        ArgumentNullException.ThrowIfNull(user);
        if (user.Identity?.IsAuthenticated != true)
            throw new UnauthorizedAccessException($"Connect Twitch to {verb} recordings.");
    }

    /// <summary>A recording in the library, with the scope of the folder it was recorded in.</summary>
    private (RecordingSummary Summary, SessionScope Scope) Locate(string recordingId, string participle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordingId);

        RecordingSummary summary = library.Find(recordingId)
            ?? throw new KeyNotFoundException("That recording is not in the library.");

        if (!SessionScope.TryCreate(
                storageOptions.Value.RecordingsRoot, summary, out SessionScope? scope))
        {
            throw new InvalidOperationException($"That recording cannot be {participle}.");
        }

        return (summary, scope);
    }

    /// <summary>
    /// Best effort: the recording is already deleted once its record is gone, so a folder that
    /// cannot be removed is logged as an orphan for the operator, never surfaced as a failure.
    /// </summary>
    private void DeleteFolder(string recordingId, string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex,
                "Deleted recording {RecordingId}, but its folder {Directory} could not be removed; it is an orphan that the library never lists. Remove it by hand.",
                recordingId, directory);
        }
    }
}
