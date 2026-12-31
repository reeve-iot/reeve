using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.MissingReferences;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.MissingReferences;

public sealed class RemovedDeviceStopPlanTests
{
    private static readonly Guid OvenPlug = Guid.Parse("0b6c1f4e-1111-4c1a-9e2b-000000000001");
    private static readonly Guid PowerMeter = Guid.Parse("0b6c1f4e-1111-4c1a-9e2b-000000000002");

    [Fact]
    public void Several_removed_devices_name_the_first_known_one_and_count_the_others() =>
        RemovedDeviceStopPlan.Detail([OvenPlug, PowerMeter], Names((OvenPlug, "Oven plug")))
            .Should().Be("Device 'Oven plug' and 1 more were removed.");

    [Fact]
    public void A_device_the_pass_cannot_name_is_given_by_its_id() =>
        RemovedDeviceStopPlan.Detail([PowerMeter], Names()).Should().Be($"Device {PowerMeter:D} was removed.");

    [Theory]
    [InlineData(AutomationTriggerMatchMode.Any, new[] { 0 }, false)]
    [InlineData(AutomationTriggerMatchMode.Any, new[] { 0, 1, 2 }, true)]
    [InlineData(AutomationTriggerMatchMode.All, new[] { 0 }, true)]
    public void A_trigger_on_a_removed_device_stops_the_automation_only_when_it_can_no_longer_fire(
        AutomationTriggerMatchMode matchMode, int[] deadTriggers, bool stops)
    {
        var automationId = Guid.NewGuid();
        Guid[] triggers = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        var misses = deadTriggers.Select(index => new MissingReference(automationId, $"trigger:{triggers[index]}", MissingReferenceKind.Device, OvenPlug));

        (RemovedDeviceStopPlan.Blocking(matchMode, triggers, misses).Count > 0).Should().Be(stops);
    }

    [Fact]
    public void A_missing_device_in_a_disabled_trigger_does_not_stop_the_automation()
    {
        var automationId = Guid.NewGuid();
        var disabledTrigger = Guid.NewGuid();
        var misses = new[] { new MissingReference(automationId, $"trigger:{disabledTrigger}", MissingReferenceKind.Device, OvenPlug) };

        RemovedDeviceStopPlan.Blocking(AutomationTriggerMatchMode.All, [Guid.NewGuid()], misses).Should().BeEmpty();
    }

    [Fact]
    public void A_removed_device_the_run_uses_stops_the_automation_even_when_its_triggers_still_fire()
    {
        var automationId = Guid.NewGuid();
        var misses = new[] { new MissingReference(automationId, "workflow:notify", MissingReferenceKind.Device, OvenPlug) };

        RemovedDeviceStopPlan.Blocking(AutomationTriggerMatchMode.Any, [Guid.NewGuid()], misses).Should().ContainSingle();
    }

    private static Func<Guid, string?> Names(params (Guid Id, string Name)[] names) =>
        names.ToDictionary(item => item.Id, item => item.Name).GetValueOrDefault;
}
