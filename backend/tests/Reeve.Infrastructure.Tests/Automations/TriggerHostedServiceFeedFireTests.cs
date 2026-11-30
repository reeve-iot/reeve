using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerHostedServiceFeedFireTests
{
    [Fact]
    public void Feed_driven_trigger_types_are_classified_as_run_everywhere()
    {
        TriggerSyncRunner.IsFeedDrivenTriggerType("StateChange").Should().BeTrue();
        TriggerSyncRunner.IsFeedDrivenTriggerType("DeviceEvent").Should().BeTrue();
        TriggerSyncRunner.IsFeedDrivenTriggerType("GeofenceEnter").Should().BeTrue();
        TriggerSyncRunner.IsFeedDrivenTriggerType("GeofenceLeave").Should().BeTrue();

        TriggerSyncRunner.IsFeedDrivenTriggerType("CameraObjectDetected").Should().BeTrue();
        TriggerSyncRunner.IsFeedDrivenTriggerType("CameraPlateRecognized").Should().BeTrue();
        TriggerSyncRunner.IsFeedDrivenTriggerType("CameraSoundDetected").Should().BeTrue();
    }

    [Fact]
    public void Periodic_and_owned_trigger_types_are_leader_only()
    {
        TriggerSyncRunner.IsFeedDrivenTriggerType("Cron").Should().BeFalse();
        TriggerSyncRunner.IsFeedDrivenTriggerType("Sun").Should().BeFalse();
        TriggerSyncRunner.IsFeedDrivenTriggerType("Webhook").Should().BeFalse();
        TriggerSyncRunner.IsFeedDrivenTriggerType("SomeUnknownType").Should().BeFalse();
    }
}
