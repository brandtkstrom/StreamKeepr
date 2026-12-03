using Microsoft.AspNetCore.Components.Authorization;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Ui;

/// <summary>
/// Keep and Stop keeping as the title block and the library row run them: one authorized call to
/// <see cref="IRecordingAdmin"/> and one user-visible outcome. The library's change
/// notification then updates every open circuit, so nothing is applied locally.
/// </summary>
public static class RecordingKeep
{
    public const string SessionEnded = "Your Twitch session ended. Reconnect to keep recordings.";

    /// <summary>
    /// What a disabled Keep control says while the recording's channel is Kept (ADR-0018): the
    /// channel's setting overrides the recording's own, so the action is unavailable.
    /// </summary>
    public const string KeptByChannel = "Kept by channel";

    public static string ActionLabel(RecordingView recording) =>
        recording.IsKeptByChannel ? KeptByChannel : recording.IsKept ? "Stop keeping" : "Keep";

    /// <summary>Flips <paramref name="recording"/>'s kept flag and reports the outcome.</summary>
    public static async Task ToggleAsync(
        IRecordingAdmin admin,
        Task<AuthenticationState>? authentication,
        RecordingView recording,
        MudBlazor.ISnackbar snackbars,
        ILogger logger)
    {
        if (authentication is null || recording.IsKeptByChannel)
            return;

        bool keep = !recording.IsKept;
        try
        {
            await admin.SetKeptAsync(
                recording.Id, keep, (await authentication).User, CancellationToken.None);
            snackbars.Show(keep ? "Recording kept" : "Recording no longer kept");
        }
        catch (KeyNotFoundException)
        {
            snackbars.Show("Recording was already deleted");
        }
        catch (UnauthorizedAccessException)
        {
            snackbars.Show(SessionEnded);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Changing whether recording {RecordingId} is kept failed.", recording.Id);
            snackbars.Show("Could not update the recording. Try again.");
        }
    }
}
