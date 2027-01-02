using AwesomeAssertions;
using Reeve.Infrastructure.Helpers;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperDependencyKeysDeviceNameTests
{
    [Theory]
    [InlineData("${device.Lamp.light.isOn}", "Lamp")]
    [InlineData("${deviceRaw.Lamp.brightness}", "Lamp")]
    public void Every_device_path_names_its_device_segment(string expression, string device)
    {
        var dependencies = ExpressionDependencyWalker.Instance.DependenciesFromSource(expression);

        HelperDependencyKeys.DeviceSegments(dependencies).Should().Equal(device);
    }

    [Fact]
    public void A_standalone_helper_names_no_device()
    {
        var dependencies = ExpressionDependencyWalker.Instance.DependenciesFromSource("${helper.vacation_mode}");

        dependencies.Should().NotBeEmpty();
        HelperDependencyKeys.DeviceSegments(dependencies).Should().BeEmpty();
    }
}
