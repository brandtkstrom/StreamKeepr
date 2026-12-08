using System.Security.Claims;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Ui;

internal sealed class TestRecordingAdmin : IRecordingAdmin
{
    public List<(string RecordingId, ClaimsPrincipal User)> Deletes { get; } = [];

    public List<(string RecordingId, bool Kept, ClaimsPrincipal User)> Keeps { get; } = [];

    /// <summary>When set, SetKeptAsync throws it instead of succeeding.</summary>
    public Exception? KeepFailure { get; set; }

    public Task SetKeptAsync(string recordingId, bool kept, ClaimsPrincipal user, CancellationToken ct)
    {
        Keeps.Add((recordingId, kept, user));
        return KeepFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
    }

    public List<(string RecordingId, double PositionSeconds, string Title, ClaimsPrincipal User)> ChapterAdds { get; } = [];

    public List<(string RecordingId, long ChapterId, string Title, ClaimsPrincipal User)> ChapterRenames { get; } = [];

    public List<(string RecordingId, long ChapterId, ClaimsPrincipal User)> ChapterDeletes { get; } = [];

    /// <summary>When set, the chapter operations throw it instead of succeeding.</summary>
    public Exception? ChapterFailure { get; set; }

    /// <summary>When set, rename waits for it before finishing, so a test can act mid-save.</summary>
    public Task? ChapterRenameGate { get; set; }

    public Task<Chapter> AddChapterAsync(
        string recordingId, double positionSeconds, string title, ClaimsPrincipal user, CancellationToken ct)
    {
        ChapterAdds.Add((recordingId, positionSeconds, title, user));
        return ChapterFailure is { } failure
            ? Task.FromException<Chapter>(failure)
            : Task.FromResult(new Chapter(Math.Floor(positionSeconds), title.Trim(), "") { CustomId = ChapterAdds.Count });
    }

    public Task RenameChapterAsync(
        string recordingId, long chapterId, string title, ClaimsPrincipal user, CancellationToken ct)
    {
        ChapterRenames.Add((recordingId, chapterId, title, user));
        return FinishRenameAsync();
    }

    private async Task FinishRenameAsync()
    {
        if (ChapterRenameGate is { } gate)
            await gate;
        if (ChapterFailure is { } failure)
            throw failure;
    }

    public Task DeleteChapterAsync(string recordingId, long chapterId, ClaimsPrincipal user, CancellationToken ct)
    {
        ChapterDeletes.Add((recordingId, chapterId, user));
        return ChapterFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
    }

    /// <summary>When set, DeleteAsync waits for it before finishing.</summary>
    public TaskCompletionSource? Gate { get; set; }

    /// <summary>When set, DeleteAsync throws it instead of succeeding.</summary>
    public Func<string, Exception?> Failure { get; set; } = _ => null;

    /// <summary>When set, TryDeleteAsync returns false when true for a recording id.</summary>
    public Func<string, bool> Held { get; set; } = _ => false;

    public async Task DeleteAsync(string recordingId, ClaimsPrincipal user, CancellationToken ct)
    {
        if (!await TryDeleteAsync(recordingId, user, ct))
            throw new InvalidOperationException("That recording is being deleted or exported.");
    }

    public async Task<bool> TryDeleteAsync(string recordingId, ClaimsPrincipal user, CancellationToken ct)
    {
        Deletes.Add((recordingId, user));
        if (Gate is not null)
            await Gate.Task;

        if (Failure(recordingId) is { } failure)
            throw failure;

        return !Held(recordingId);
    }
}
