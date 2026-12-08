using Microsoft.AspNetCore.Components.Authorization;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Ui;

/// <summary>
/// Adding, renaming and deleting custom chapters as the player popover and the chapter list run
/// them: one authorized call to <see cref="IRecordingAdmin"/> and, on failure, the inline message
/// the open popover or row shows. Nothing is applied locally: the library's change notification
/// carries the new chapters to every open view.
/// </summary>
public static class ChapterEdits
{
    public static readonly string TitleRule =
        $"Enter a title of 1 to {CustomChapterInput.MaxTitleLength} characters.";

    public const string PositionRule = "There is no valid playback position for a chapter.";
    public const string NotFound = "This chapter or recording no longer exists.";
    public const string SessionEnded = "Your Twitch session ended. Reconnect to edit chapters.";
    public const string Failed = "Could not save the chapter. Try again.";
    public const string DeleteFailed = "Could not delete the chapter. Try again.";

    /// <summary>True when the caller may see the chapter editing controls.</summary>
    public static async Task<bool> CanEditAsync(Task<AuthenticationState>? authentication) =>
        authentication is not null && (await authentication).User.Identity?.IsAuthenticated == true;

    /// <summary>The title rule for <paramref name="title"/>, or null when it can be saved.</summary>
    public static string? TitleError(string? title)
    {
        int length = title?.Trim().Length ?? 0;
        return length is 0 or > CustomChapterInput.MaxTitleLength ? TitleRule : null;
    }

    /// <summary>Adds a chapter; null on success, else the inline error.</summary>
    public static Task<string?> AddAsync(
        IRecordingAdmin admin,
        Task<AuthenticationState>? authentication,
        string recordingId,
        double positionSeconds,
        string title,
        ILogger logger) =>
        RunAsync(authentication, title, Failed, logger, recordingId, user =>
            admin.AddChapterAsync(recordingId, positionSeconds, title, user, CancellationToken.None));

    /// <summary>Renames a custom chapter; null on success, else the inline error.</summary>
    public static Task<string?> RenameAsync(
        IRecordingAdmin admin,
        Task<AuthenticationState>? authentication,
        string recordingId,
        long chapterId,
        string title,
        ILogger logger) =>
        RunAsync(authentication, title, Failed, logger, recordingId, user =>
            admin.RenameChapterAsync(recordingId, chapterId, title, user, CancellationToken.None));

    /// <summary>Deletes a custom chapter; null on success, else the inline error.</summary>
    public static Task<string?> DeleteAsync(
        IRecordingAdmin admin,
        Task<AuthenticationState>? authentication,
        string recordingId,
        long chapterId,
        ILogger logger) =>
        RunAsync(authentication, title: null, DeleteFailed, logger, recordingId, user =>
            admin.DeleteChapterAsync(recordingId, chapterId, user, CancellationToken.None));

    private static async Task<string?> RunAsync(
        Task<AuthenticationState>? authentication,
        string? title,
        string failedMessage,
        ILogger logger,
        string recordingId,
        Func<System.Security.Claims.ClaimsPrincipal, Task> operation)
    {
        if (authentication is null)
            return SessionEnded;
        if (title is not null && TitleError(title) is { } titleError)
            return titleError;

        try
        {
            await operation((await authentication).User);
            return null;
        }
        // Only the input rules CustomChapterInput documents map to inline rule messages; any other
        // argument error (a blank recording id, a missing user) is a defect and is logged below.
        catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "seconds")
        {
            return PositionRule;
        }
        catch (ArgumentException ex) when (ex is not ArgumentOutOfRangeException && ex.ParamName == "title")
        {
            return TitleRule;
        }
        catch (KeyNotFoundException)
        {
            return NotFound;
        }
        catch (UnauthorizedAccessException)
        {
            return SessionEnded;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Changing a chapter of recording {RecordingId} failed.", recordingId);
            return failedMessage;
        }
    }
}
