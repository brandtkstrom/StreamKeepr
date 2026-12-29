using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Ui;

/// <summary>In-memory <see cref="IViewingStore"/> that records every call.</summary>
internal sealed class TestViewingStore : IViewingStore
{
    public Dictionary<(Viewer Viewer, string RecordingId), double> Positions { get; } = [];

    public HashSet<(Viewer Viewer, string RecordingId)> Seen { get; } = [];

    public List<(Viewer Viewer, string RecordingId)> Cleared { get; } = [];

    public List<(Viewer Viewer, string RecordingId, double PositionSec)> Ends { get; } = [];

    public List<string> Forgotten { get; } = [];

    public List<Viewer> Claims { get; } = [];

    public event Action? Changed;

    public double? ResumePosition(Viewer viewer, string recordingId) =>
        Positions.TryGetValue((viewer, recordingId), out double position) ? position : null;

    public bool IsSeen(Viewer viewer, string recordingId) => Seen.Contains((viewer, recordingId));

    public Task SavePositionAsync(Viewer viewer, string recordingId, double positionSec)
    {
        Positions[(viewer, recordingId)] = positionSec;
        return RaiseChanged();
    }

    public Task ClearPositionAsync(Viewer viewer, string recordingId)
    {
        Positions.Remove((viewer, recordingId));
        Cleared.Add((viewer, recordingId));
        return RaiseChanged();
    }

    public Task ReachedEndAsync(Viewer viewer, string recordingId, double positionSec)
    {
        Ends.Add((viewer, recordingId, positionSec));
        return SetSeenAsync(viewer, recordingId, seen: true);
    }

    public Task SetSeenAsync(Viewer viewer, string recordingId, bool seen)
    {
        if (seen)
            Seen.Add((viewer, recordingId));
        else
            Seen.Remove((viewer, recordingId));
        return RaiseChanged();
    }

    public Task ForgetAsync(string recordingId)
    {
        foreach ((Viewer Viewer, string RecordingId) key in Positions.Keys.Where(key => key.RecordingId == recordingId).ToArray())
            Positions.Remove(key);
        Seen.RemoveWhere(key => key.RecordingId == recordingId);
        Forgotten.Add(recordingId);
        return RaiseChanged();
    }

    public Task ClaimAsync(Viewer viewer)
    {
        Claims.Add(viewer);
        return Task.CompletedTask;
    }

    private Task RaiseChanged()
    {
        Changed?.Invoke();
        return Task.CompletedTask;
    }
}
