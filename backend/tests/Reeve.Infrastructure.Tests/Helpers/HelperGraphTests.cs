using AwesomeAssertions;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperGraphTests
{
    [Fact]
    public void Device_and_key_lookups_follow_names_and_keep_duplicate_device_names()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var helper = Guid.NewGuid();
        var devices = DeviceState.Load(
        [new DeviceRow(first, "Lamp", "Light", null, []), new DeviceRow(second, "Lamp", "Light", null, [])], 1, 0);
        var state = HelperState.Load([new HelperRow(helper, "status", null)], [(helper, "device:Lamp:Light:state"), (helper, "deviceRaw:Lamp")]);

        var graph = HelperGraph.Build(state, devices);

        graph.DependentsOfDevice(first).Should().BeEquivalentTo([helper]);
        graph.DependentsOfDevice(second).Should().BeEquivalentTo([helper]);
        graph.DependentsOfDeviceName("Lamp").Should().BeEquivalentTo([helper]);
        graph.DependentsOfKey("deviceRaw:Lamp").Should().BeEquivalentTo([helper]);
        graph.DependentsOfDevice(Guid.NewGuid()).Should().BeEmpty();
    }

    [Fact]
    public void Attached_helper_uses_the_device_name_from_its_graph_generation()
    {
        var deviceId = Guid.NewGuid();
        var helperId = Guid.NewGuid();
        var device = DeviceState.Load([new DeviceRow(deviceId, "Galley", "Light", null, [])], 1, 0);
        var helper = HelperState.Load([new HelperRow(helperId, "temperature", deviceId)], [(helperId, "device:Galley:Sensor:value"), (helperId, "now:minute")]);
        var graph = HelperGraph.Build(helper, device);

        graph.DependentsOfDevice(deviceId).Should().Contain(helperId);
        graph.DeviceNameOf(deviceId).Should().Be("Galley");
        graph.ClockDependents.Should().Contain(helperId);
    }

    [Fact]
    public void Renaming_a_device_closes_a_cycle_through_its_attached_helper()
    {
        var deviceId = Guid.NewGuid();
        var attached = Guid.NewGuid();
        var other = Guid.NewGuid();
        var helpers = HelperState.Load(
            [new HelperRow(attached, "temperature", deviceId), new HelperRow(other, "outside", null)],
            [(attached, "device:Galley:Sensor:value"), (attached, "helper:outside"), (other, "helper:kitchen:temperature")]);

        var before = HelperGraph.Build(helpers, DeviceState.Load([new DeviceRow(deviceId, "Galley", "Light", null, [])], 1, 0));
        var after = HelperGraph.Build(helpers, DeviceState.Load([new DeviceRow(deviceId, "kitchen", "Light", null, [])], 2, 0));

        before.IsCycleMember(attached).Should().BeFalse();
        after.IsCycleMember(attached).Should().BeTrue();
        after.IsCycleMember(other).Should().BeTrue();
    }

    [Fact]
    public void Deleting_a_device_opens_the_cycle_through_its_attached_helper()
    {
        var deviceId = Guid.NewGuid();
        var attached = Guid.NewGuid();
        var other = Guid.NewGuid();
        var helpers = HelperState.Load(
            [new HelperRow(attached, "temperature", deviceId), new HelperRow(other, "outside", null)],
            [(attached, "device:Galley:Sensor:value"), (attached, "helper:outside"), (other, "helper:Galley:temperature")]);
        var withDevice = HelperGraph.Build(helpers, DeviceState.Load([new DeviceRow(deviceId, "Galley", "Light", null, [])], 1, 0));
        var deleted = HelperGraph.Build(helpers, DeviceState.Load([], 2, 0));

        withDevice.IsCycleMember(attached).Should().BeTrue();
        deleted.IsCycleMember(attached).Should().BeFalse();
        deleted.IsCycleMember(other).Should().BeFalse();
    }
}
