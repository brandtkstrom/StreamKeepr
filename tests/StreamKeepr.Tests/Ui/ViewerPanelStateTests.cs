using StreamKeepr.Components.Features.Player;

namespace StreamKeepr.Tests.Ui;

/// <summary>The recording-keyed sample availability shared by the Viewers panel and its title chip.</summary>
public sealed class ViewerPanelStateTests
{
    [Fact]
    public void Availability_is_keyed_to_the_recording_and_changes_only_on_a_change()
    {
        var state = new ViewerPanelState();
        int changes = 0;
        state.Changed += () => changes++;

        state.Set("r1", true);
        Assert.True(state.HasSamplesFor("r1"));
        Assert.False(state.HasSamplesFor("r2"));
        Assert.Equal(1, changes);

        state.Set("r1", true);
        Assert.Equal(1, changes);

        state.Set("r1", false);
        Assert.False(state.HasSamplesFor("r1"));
        Assert.Equal(2, changes);

        state.Set("r2", true);
        Assert.False(state.HasSamplesFor("r1"));
        Assert.True(state.HasSamplesFor("r2"));
        Assert.Equal(3, changes);
    }
}
