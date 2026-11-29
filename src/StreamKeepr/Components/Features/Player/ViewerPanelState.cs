namespace StreamKeepr.Components.Features.Player;

/// <summary>
/// The current recording's viewer-sample availability, shared by the Viewers panel (which owns
/// the chart's samples callback) and the title-row viewer chip. Keeping it in one scoped object
/// means the chip can only enable when the panel itself is ready to open, and a recording change
/// cannot leave the previous recording's availability behind.
/// </summary>
public sealed class ViewerPanelState
{
    private string? _recordingId;
    private bool _hasSamples;

    public event Action? Changed;

    public bool HasSamplesFor(string recordingId) =>
        _hasSamples && string.Equals(_recordingId, recordingId, StringComparison.Ordinal);

    public void Set(string recordingId, bool hasSamples)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordingId);

        if (string.Equals(_recordingId, recordingId, StringComparison.Ordinal) &&
            _hasSamples == hasSamples)
        {
            return;
        }

        _recordingId = recordingId;
        _hasSamples = hasSamples;
        Changed?.Invoke();
    }
}
