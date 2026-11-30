using AwesomeAssertions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class OfflineTargetRunFailureTests
{
    public static TheoryData<Exception> OfflineFailures() => new()
    {
        new DeviceTargetException(WorkflowDeviceTargetCodes.DeviceOffline, "Device 'x' is offline."),
        new DeviceOfflineCommandException(),
        Scene(SkippedSceneActionReason.DeviceOffline, SkippedSceneActionReason.DeviceTimeout),
    };

    [Theory]
    [MemberData(nameof(OfflineFailures))]
    public void A_node_that_failed_because_its_device_is_offline_is_a_known_failure_with_its_node(Exception cause)
    {
        var failure = new WorkflowNodeExecutionException("Node failed.", "read-power", "GetProperty", cause);

        OfflineTargetRunFailure.Of(failure).Should().Be(new OfflineTargetRunFailure.Reason(cause.Message, "read-power"));
    }

    [Theory]
    [InlineData(SkippedSceneActionReason.DeviceNotFound, SkippedSceneActionReason.DeviceNotFound)]
    [InlineData(SkippedSceneActionReason.DeviceOffline, SkippedSceneActionReason.DeviceAccessDenied)]
    [InlineData(SkippedSceneActionReason.ValidationRejected, SkippedSceneActionReason.ValidationRejected)]
    public void A_scene_that_reached_no_device_for_another_reason_than_offline_is_not_an_offline_failure(
        SkippedSceneActionReason first, SkippedSceneActionReason second)
    {
        OfflineTargetRunFailure.Of(new WorkflowNodeExecutionException("Node failed.", "n", "ActivateScene", Scene(first, second)))
            .Should().BeNull();
    }

    internal static SceneNotDeliveredException Scene(params SkippedSceneActionReason[] reasons) =>
        new(Guid.NewGuid(), [.. reasons.Select(reason => new SkippedSceneAction(Guid.NewGuid(), "light.isOn", reason, null))]);

    [Fact]
    public void Any_other_failure_stays_an_error()
    {
        OfflineTargetRunFailure.Of(new WorkflowNodeExecutionException("Node failed.", "n", "GetProperty",
            new DeviceTargetException(WorkflowDeviceTargetCodes.DeviceNotFound, "Gone."))).Should().BeNull();
        OfflineTargetRunFailure.Of(new InvalidOperationException("boom")).Should().BeNull();
    }
}
