using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Scenes;

namespace Reeve.Mobile.Tests;

public sealed class ChangeStripStateTests
{
    private static SceneActivationResult Activation(int dispatched) =>
        new(dispatched, Array.Empty<SkippedSceneAction>());

    [Fact]
    public void FromSceneActivation_reads_leaving_dot_n_things_changed()
    {
        var state = ChangeStrip.FromSceneActivation(Activation(7));

        state.Message.Should().Be("Leaving · 7 things changed");
        state.Visible.Should().BeTrue();
    }

    [Fact]
    public void FromSceneActivation_singularizes_a_single_change()
    {
        var state = ChangeStrip.FromSceneActivation(Activation(1));

        state.Message.Should().Be("Leaving · 1 thing changed");
    }

    [Fact]
    public void FromMultiDeviceAction_without_label_reads_n_things_changed()
    {
        ChangeStrip.FromMultiDeviceAction(3).Message.Should().Be("3 things changed");
    }

    [Fact]
    public void FromMultiDeviceAction_with_label_prefixes_the_action()
    {
        ChangeStrip.FromMultiDeviceAction(3, "Turn all off").Message.Should().Be("Turn all off · 3 things changed");
    }

    [Fact]
    public void FromMultiDeviceAction_singularizes_a_single_change()
    {
        ChangeStrip.FromMultiDeviceAction(1).Message.Should().Be("1 thing changed");
    }
}
