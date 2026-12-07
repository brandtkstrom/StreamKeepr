using System.Security.Claims;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Domain;
using StreamKeepr.Hosting;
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
    /// says no; a later attempt can succeed. <paramref name="stillEligible"/> sees the library's
    /// entry, with the kept flag taken from the stored record, once the session lock is held, so a
    /// change made by another admin action (such as Keep) after the caller chose the recording
    /// is honoured even if the library has not caught up.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The recording is not in the library, or was already deleted.</exception>
    /// <exception cref="InvalidOperationException">The recording is still being captured or cannot be resolved.</exception>
    Task<bool> TryDeleteAsync(
        string recordingId, CancellationToken ct, Func<RecordingSummary, bool>? stillEligible = null);
}

/// <summary>
/// Administers one session. A user's delete authorizes, then runs the shared delete core
/// (<see cref="IRecordingDeleter"/>): it checks the export lease, holds the session lock,
/// re-reads the session record, then removes the library entry, the record with every row that
/// cascades from it, the folder (best effort), and the cached watch progress. Export files live
/// outside the session folder and are kept.
/// </summary>
public sealed class RecordingAdmin(
    RecordingLibrary library,
    SessionStore sessions,
    IProgressStore progress,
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
        (_, string directory) = Locate(recordingId, "keep");

        await sessions.SetKeptAsync(directory, kept, ct).ConfigureAwait(false);
    }

    public Task<bool> TryDeleteAsync(
        string recordingId,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        Authorize(recordingId, user, "delete");
        return TryDeleteAsync(recordingId, ct);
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
        string recordingId, CancellationToken ct, Func<RecordingSummary, bool>? stillEligible = null)
    {
        (RecordingSummary summary, string directory) = Locate(recordingId, "delete");

        // The guard closes the check-then-delete race with ExportService.Start: once it is
        // held, no new export can acquire the recording until the folder is gone.
        using IDisposable? delete = leases.TryBeginDelete(recordingId);
        if (delete is null)
            return false;

        SemaphoreSlim gate = sessions.LockFor(directory);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        bool deleted = false;
        try
        {
            SessionRecord? record = await sessions.TryLoadAsync(directory, ct).ConfigureAwait(false);
            if (record is null || !string.Equals(record.Id, recordingId, StringComparison.Ordinal))
                throw new KeyNotFoundException("That recording was already deleted.");

            if (!string.Equals(record.Channel, summary.Channel, StringComparison.Ordinal))
                throw new InvalidOperationException("That recording cannot be deleted.");

            if (record.Status != SessionStatus.Complete)
                throw new InvalidOperationException("That recording is still being captured.");

            // Keep takes this same lock, so the record just read is current. The library entry can
            // lag it (a failed projection is only logged), so the stored kept flag wins.
            if (stillEligible is not null)
            {
                RecordingSummary current = library.Find(recordingId)
                    ?? throw new KeyNotFoundException("That recording was already deleted.");
                if (!stillEligible(current with { IsKept = record.IsKept }))
                    return false;
            }

            // The library entry goes first so reads return 404 at once. The record goes before
            // the folder so a deleted recording never returns on restart: the library is built
            // from the record store only, and a folder without a record is never read.
            // Removing the entry also drops the resume position, so keep it for a rollback.
            double? resumePosition = progress.Get(recordingId);
            library.Remove(recordingId);
            try
            {
                await sessions.DeleteRecordAsync(recordingId, ct).ConfigureAwait(false);
            }
            catch
            {
                // Nothing was deleted: list the recording again rather than hide it until restart.
                library.Upsert(summary);
                await RestoreResumePositionAsync(recordingId, resumePosition).ConfigureAwait(false);
                throw;
            }

            // The delete is committed: finish the cleanup even if the caller cancels now.
            DeleteFolder(recordingId, directory);
            await progress.ClearAsync(recordingId, CancellationToken.None).ConfigureAwait(false);
            storage.Refresh();
            deleted = true;
            logger.LogInformation(
                "Deleted recording {RecordingId} from {Directory}.", recordingId, directory);
        }
        finally
        {
            gate.Release();
        }

        if (deleted)
            sessions.ForgetLock(directory);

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

    /// <summary>A recording in the library whose folder resolves inside the recordings root.</summary>
    private (RecordingSummary Summary, string Directory) Locate(string recordingId, string verb)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordingId);

        RecordingSummary summary = library.Find(recordingId)
            ?? throw new KeyNotFoundException("That recording is not in the library.");

        if (!Session.IsValidId(summary.Id) ||
            !RecordingsPath.TryResolve(
                storageOptions.Value.RecordingsRoot,
                [summary.Channel, summary.Id],
                out string directory))
        {
            throw new InvalidOperationException(
                $"That recording cannot be {(verb == "keep" ? "kept" : "deleted")}.");
        }

        return (summary, directory);
    }

    /// <summary>
    /// Best effort, during a rollback: a failure is logged so the caller still sees why the
    /// delete failed. The viewer then starts from the beginning, which loses nothing else.
    /// </summary>
    private async Task RestoreResumePositionAsync(string recordingId, double? position)
    {
        if (position is not double seconds)
            return;

        try
        {
            await progress.SetAsync(recordingId, seconds, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (RecordStoreFailures.IsStoreFailure(ex))
        {
            logger.LogWarning(ex,
                "Could not restore the resume position of recording {RecordingId} after its delete failed.",
                recordingId);
        }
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
