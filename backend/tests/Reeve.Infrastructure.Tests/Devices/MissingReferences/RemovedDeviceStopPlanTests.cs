using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.MissingReferences;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.MissingReferences;

public sealed class RemovedDeviceStopPlanTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 9, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid OvenPlug = Guid.Parse("0b6c1f4e-1111-4c1a-9e2b-000000000001");
    private static readonly Guid PowerMeter = Guid.Parse("0b6c1f4e-1111-4c1a-9e2b-000000000002");

    [Fact]
    public void A_running_automation_with_a_removed_device_is_stopped_and_reported_naming_the_device()
    {
        var shedLoad = Make("High power - shed load", enabled: true);
        var misses = Misses((shedLoad, OvenPlug, "input:Device"), (shedLoad, PowerMeter, "workflow:read-meter"));

        var stopped = RemovedDeviceStopPlan.Stop([shedLoad], misses, Names((OvenPlug, "Oven plug")), Now);

        stopped.Should().ContainSingle().Which.Should().Be(new Reeve.Application.Devices.ModelFindings.DisabledAutomation(
            shedLoad.Id, "High power - shed load", "Device 'Oven plug' and 1 more were removed."));
        shedLoad.IsEnabled.Should().BeFalse();
        shedLoad.DisabledReason.Should().Be(AutomationDisabledReasons.DeviceRemoved);
    }

    [Fact]
    public void An_automation_already_stopped_is_not_reported_on_the_next_pass()
    {
        var shedLoad = Make("High power - shed load", enabled: true);
        var misses = Misses((shedLoad, OvenPlug, "input:Device"));
        RemovedDeviceStopPlan.Stop([shedLoad], misses, Names((OvenPlug, "Oven plug")), Now);

        RemovedDeviceStopPlan.Stop([shedLoad], misses, Names(), Now.AddMinutes(1)).Should().BeEmpty();

        shedLoad.DisabledDetail.Should().Be("Device 'Oven plug' was removed.");
    }

    [Fact]
    public void An_automation_whose_devices_all_exist_keeps_running()
    {
        var bedroom = Make("Bedroom too warm", enabled: true);

        RemovedDeviceStopPlan.Stop([bedroom], Misses(), Names(), Now).Should().BeEmpty();

        bedroom.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public void A_device_the_pass_cannot_name_is_given_by_its_id()
    {
        RemovedDeviceStopPlan.Detail([PowerMeter], Names()).Should().Be($"Device {PowerMeter:D} was removed.");
    }

    [Fact]
    public void A_stopped_automation_resumes_only_once_nothing_it_uses_is_missing()
    {
        var rewired = Make("Morning routine", enabled: true);
        var stillBroken = Make("Evening routine", enabled: true);
        var operatorOff = Make("Weekday wake-up", enabled: false);
        RemovedDeviceStopPlan.Stop([rewired, stillBroken], Misses((rewired, OvenPlug, "input:Device"), (stillBroken, OvenPlug, "input:Device")),
            Names(), Now);

        var resumed = RemovedDeviceStopPlan.Resume([rewired, stillBroken, operatorOff], Misses((stillBroken, OvenPlug, "input:Device")), Now.AddMinutes(5));

        resumed.Select(item => item.Id).Should().Equal(rewired.Id);
        rewired.IsEnabled.Should().BeTrue();
        stillBroken.IsEnabled.Should().BeFalse();
        operatorOff.IsEnabled.Should().BeFalse();
    }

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

    private static Automation Make(string name, bool enabled) =>
        new(Guid.NewGuid(), name, null, Guid.NewGuid(), null, enabled, false, Guid.NewGuid(), Now);

    private static ILookup<Guid, MissingReference> Misses(params (Automation Automation, Guid DeviceId, string Location)[] misses) =>
        misses.Select(miss => new MissingReference(miss.Automation.Id, miss.Location, MissingReferenceKind.Device, miss.DeviceId))
            .ToLookup(miss => miss.ObjectId);

    private static Func<Guid, string?> Names(params (Guid Id, string Name)[] names) =>
        names.ToDictionary(item => item.Id, item => item.Name).GetValueOrDefault;
}
