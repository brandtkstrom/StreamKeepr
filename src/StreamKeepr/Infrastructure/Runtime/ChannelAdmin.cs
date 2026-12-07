using System.Security.Claims;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Infrastructure.Runtime;

/// <summary>How many of a removed channel's recordings were deleted, and how many could not be.</summary>
public sealed record ChannelRemovalResult(int Deleted, int Failed);

/// <summary>User-authorized channel removal orchestration (ADR-0018).</summary>
public interface IChannelAdmin
{
    /// <summary>
    /// Authorizes <paramref name="user"/>, stops and finalizes any open capture, and removes the
    /// channel from the watched list (atomically stamping a Kept channel's sessions individually
    /// Kept in the record store). When <paramref name="deleteRecordings"/> is true, cancels any
    /// active export for each owned recording and retries held delete leases before counting each
    /// failure in the returned result; recordings that fail to delete retain their kept flag.
    /// </summary>
    Task<ChannelRemovalResult> RemoveAsync(
        string login, bool deleteRecordings, ClaimsPrincipal user, CancellationToken ct);
}

/// <summary>
/// Orchestrates user-initiated channel removal behind one backend seam, keeping export
/// cancellation and lease-release retries out of Blazor view models.
/// </summary>
public sealed class ChannelAdmin(
    IChannelControl control,
    RecordingLibrary library,
    IRecordingAdmin recordings,
    IExportService exports,
    TimeProvider clock,
    ILogger<ChannelAdmin> logger) : IChannelAdmin
{
    internal const int DeleteAttempts = 10;
    internal static readonly TimeSpan DeleteRetryDelay = TimeSpan.FromMilliseconds(200);

    public async Task<ChannelRemovalResult> RemoveAsync(
        string login, bool deleteRecordings, ClaimsPrincipal user, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(login);
        ArgumentNullException.ThrowIfNull(user);
        if (user.Identity?.IsAuthenticated != true)
            throw new UnauthorizedAccessException("An admin must be signed in with Twitch.");

        await control.RemoveChannelAsync(login, ct).ConfigureAwait(false);
        if (!deleteRecordings)
            return new ChannelRemovalResult(0, 0);

        // Read after removal: the capture it finalized is a complete recording by now, and the
        // channel can no longer start another.
        RecordingSummary[] owned = library.All
            .Where(recording => string.Equals(recording.Channel, login, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        int deleted = 0, failed = 0;
        foreach (RecordingSummary recording in owned)
        {
            if (await TryDeleteAsync(recording.Id, user, ct).ConfigureAwait(false))
                deleted++;
            else
                failed++;
        }

        logger.LogInformation(
            "Channel control {Action} applied to {Channel}: {Deleted} deleted, {Failed} failed.",
            "DeleteRecordings", login, deleted, failed);
        return new ChannelRemovalResult(deleted, failed);
    }

    /// <summary>
    /// Cancels the recording's active export, then deletes it through the authorized admin seam.
    /// A cancelled running export releases its lease asynchronously, so a delete that reports
    /// "held" is retried briefly.
    /// </summary>
    private async Task<bool> TryDeleteAsync(string recordingId, ClaimsPrincipal user, CancellationToken ct)
    {
        try
        {
            if (exports.FindByRecording(recordingId) is { IsActive: true } export)
                exports.Cancel(export.Id, user);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            // The export finished or vanished on its own: nothing left to cancel.
        }

        for (int attempt = 1; attempt <= DeleteAttempts; attempt++)
        {
            try
            {
                if (await recordings.TryDeleteAsync(recordingId, user, ct).ConfigureAwait(false))
                    return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not delete recording {RecordingId}.", recordingId);
                return false;
            }

            if (attempt < DeleteAttempts)
                await Task.Delay(DeleteRetryDelay, clock, ct).ConfigureAwait(false);
        }

        logger.LogWarning("Recording {RecordingId} stayed held by an export or delete.", recordingId);
        return false;
    }
}
