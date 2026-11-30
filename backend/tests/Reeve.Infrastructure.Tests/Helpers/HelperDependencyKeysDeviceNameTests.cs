using AwesomeAssertions;
using Reeve.Infrastructure.Helpers;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperDependencyKeysDeviceNameTests
{
    [Theory]
    [InlineData("${helper.Lamp.night_mode}", "Lamp")]
    [InlineData("${device.Lamp.light.isOn}", "Lamp")]
    [InlineData("${deviceRaw.Lamp.brightness}", "Lamp")]
    public void Every_path_that_reads_a_device_names_it(string expression, string device)
    {
        var dependencies = ExpressionDependencyWalker.Instance.DependenciesFromSource(expression);

        var names = HelperDependencyKeys.DeviceNames(dependencies);
        foreach (var key in dependencies)
            if (HelperDependencyKeys.HelperDeviceNameOf(key) is { } name)
                names.Add(name);

        names.Should().Equal(device);
    }

    [Fact]
    public void A_standalone_helper_names_no_device()
    {
        var dependencies = ExpressionDependencyWalker.Instance.DependenciesFromSource("${helper.vacation_mode}");

        dependencies.Should().NotBeEmpty();
        dependencies.Select(HelperDependencyKeys.HelperDeviceNameOf).Should().OnlyContain(name => name == null);
    }
}
