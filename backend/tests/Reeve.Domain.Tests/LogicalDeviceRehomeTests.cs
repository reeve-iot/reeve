using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class LogicalDeviceRehomeTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Rehoming_the_only_source_creates_a_replacement_and_retires_the_owner()
    {
        var source = Source("Light");
        var old = new LogicalDevice(Guid.NewGuid(), "Light", "Pinned lamp", Guid.NewGuid(), source, Now, true);
        old.SelectActiveSource(Now.AddSeconds(1));

        var result = LogicalDevice.RehomeSource(old, source.Id, "Switch", null, Guid.NewGuid(), Now.AddMinutes(1));

        result.Target.DeviceType.Should().Be("Switch");
        result.Target.FriendlyName.Should().Be("Pinned lamp");
        result.Target.IsFriendlyNameUserSet.Should().BeTrue();
        result.Target.RoomId.Should().Be(old.RoomId);
        result.Target.Sources.Single().DeviceType.Should().Be("Switch");
        old.IsRetired.Should().BeTrue();
        old.ReplacedByDeviceId.Should().Be(result.Target.Id);
        old.RehomedSourceId.Should().Be(source.Id);
        old.LastActiveSourceId.Should().BeNull();
    }

    [Fact]
    public void Rehoming_a_source_from_a_merged_device_keeps_remaining_sources_contiguous()
    {
        var first = Source("Light");
        var old = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, first, Now);
        var moved = Source("Light");
        old.AttachSource(moved, Now.AddSeconds(1));
        var remaining = Source("Light");
        old.AttachSource(remaining, Now.AddSeconds(2));

        var result = LogicalDevice.RehomeSource(old, moved.Id, "Switch", null, Guid.NewGuid(), Now.AddMinutes(1));

        old.Sources.Select(s => s.Priority).Should().Equal(0, 1);
        old.IsRetired.Should().BeFalse();
        result.Target.Sources.Single().Should().BeSameAs(moved);
    }

    [Fact]
    public void Rehoming_one_of_two_sources_leaves_the_owner_active_with_the_other()
    {
        var kept = Source("Light");
        var old = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, kept, Now);
        var moved = Source("Light");
        old.AttachSource(moved, Now.AddSeconds(1));

        var result = LogicalDevice.RehomeSource(old, moved.Id, "Switch", null, Guid.NewGuid(), Now.AddMinutes(1));

        old.IsRetired.Should().BeFalse();
        old.Sources.Should().ContainSingle().Which.Should().BeSameAs(kept);
        result.Target.Sources.Should().ContainSingle().Which.Should().BeSameAs(moved);
    }

    [Fact]
    public void A_device_that_still_holds_a_source_cannot_be_retired()
    {
        var old = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, Source("Light"), Now);

        var act = () => old.Retire(Guid.NewGuid(), Guid.NewGuid(), Now.AddMinutes(1));

        act.Should().Throw<InvalidLogicalDeviceOperationDomainException>();
        old.IsRetired.Should().BeFalse();
    }

    [Fact]
    public void Rehoming_back_clears_retirement_and_invalid_targets_are_refused()
    {
        var source = Source("Light");
        var old = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, Now);
        var replacement = LogicalDevice.RehomeSource(old, source.Id, "Switch", null, Guid.NewGuid(), Now.AddMinutes(1)).Target;
        var returned = LogicalDevice.RehomeSource(replacement, source.Id, "Light", old, Guid.NewGuid(), Now.AddMinutes(2));
        returned.Target.Should().BeSameAs(old);
        old.IsRetired.Should().BeFalse();
        old.ReplacedByDeviceId.Should().BeNull();
        old.RetiredAtUtc.Should().BeNull();
        old.RehomedSourceId.Should().BeNull();

        var invalidOwnerSource = Source("Light");
        var invalidOwner = new LogicalDevice(Guid.NewGuid(), "Light", "Other", null, invalidOwnerSource, Now);
        var notRetired = new LogicalDevice(Guid.NewGuid(), "Switch", "Other switch", null, Source("Switch"), Now);
        FluentActions.Invoking(() => LogicalDevice.RehomeSource(invalidOwner, invalidOwnerSource.Id, "Switch", notRetired, Guid.NewGuid(), Now.AddMinutes(3)))
            .Should().Throw<InvalidLogicalDeviceOperationDomainException>();
        var retiredWrongTypeSource = Source("Light");
        var wrongTypeTarget = new LogicalDevice(Guid.NewGuid(), "Light", "Wrong type", null, retiredWrongTypeSource, Now);
        LogicalDevice.RehomeSource(wrongTypeTarget, retiredWrongTypeSource.Id, "Switch", null, Guid.NewGuid(), Now.AddMinutes(1));
        FluentActions.Invoking(() => LogicalDevice.RehomeSource(invalidOwner, invalidOwnerSource.Id, "Switch", wrongTypeTarget, Guid.NewGuid(), Now.AddMinutes(3)))
            .Should().Throw<InvalidLogicalDeviceOperationDomainException>();
    }

    [Fact]
    public void Retired_devices_refuse_source_attachment()
    {
        var source = Source("Light");
        var old = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, Now);
        LogicalDevice.RehomeSource(old, source.Id, "Switch", null, Guid.NewGuid(), Now.AddMinutes(1));

        FluentActions.Invoking(() => old.AttachSource(Source("Light"), Now.AddMinutes(2)))
            .Should().Throw<InvalidLogicalDeviceOperationDomainException>();
    }

    [Fact]
    public void Reclassify_only_changes_an_unknown_logical_device()
    {
        var source = Source("Unknown");
        var device = new LogicalDevice(Guid.NewGuid(), "Unknown", "Device", null, source, Now);
        device.ReclassifySingleSource(source.Id, "Light", Now.AddMinutes(1));
        device.DeviceType.Should().Be("Light");

        var concrete = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, Source("Light"), Now);
        var before = concrete.Sources.Single().DeviceType;
        concrete.ReclassifySingleSource(concrete.Sources.Single().Id, "Switch", Now.AddMinutes(1));
        concrete.DeviceType.Should().Be("Light");
        concrete.Sources.Single().DeviceType.Should().Be(before);
    }

    [Fact]
    public void A_water_heater_starts_out_of_the_average_temperature_and_can_be_put_back()
    {
        new LogicalDevice(Guid.NewGuid(), "Thermometer", "Hall", null, Source("Thermometer"), Now)
            .ExcludeFromAverageTemperature.Should().BeFalse();

        var heater = new LogicalDevice(Guid.NewGuid(), "WaterHeater", "Boiler", null, Source("WaterHeater"), Now);
        heater.ExcludeFromAverageTemperature.Should().BeTrue();
        heater.SetExcludeFromAverageTemperature(false, Now.AddMinutes(1));
        heater.ExcludeFromAverageTemperature.Should().BeFalse();

        var source = Source("Unknown");
        var reclassified = new LogicalDevice(Guid.NewGuid(), "Unknown", "Device", null, source, Now);
        reclassified.ReclassifySingleSource(source.Id, "WaterHeater", Now.AddMinutes(1));
        reclassified.ExcludeFromAverageTemperature.Should().BeTrue();
    }

    private static DeviceSource Source(string type) => new(Guid.NewGuid(), Guid.NewGuid().ToString(), type, null, Now);
}
