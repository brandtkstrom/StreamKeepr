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

    /// <summary>When set, DeleteAsync waits for it before finishing.</summary>
    public TaskCompletionSource? Gate { get; set; }

    /// <summary>When set, DeleteAsync throws it instead of succeeding.</summary>
    public Func<string, Exception?> Failure { get; set; } = _ => null;

    public async Task DeleteAsync(string recordingId, ClaimsPrincipal user, CancellationToken ct)
    {
        Deletes.Add((recordingId, user));
        if (Gate is not null)
            await Gate.Task;

        if (Failure(recordingId) is { } failure)
            throw failure;
    }
}
