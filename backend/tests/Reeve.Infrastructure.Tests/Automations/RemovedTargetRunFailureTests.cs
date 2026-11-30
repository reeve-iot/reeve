using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class RemovedTargetRunFailureTests
{
    [Fact]
    public void A_node_that_failed_on_a_removed_device_is_a_known_failure_with_its_node()
    {
        var failure = new WorkflowNodeExecutionException("Node failed.", "read-power", "GetProperty",
            new DeviceTargetException(WorkflowDeviceTargetCodes.DeviceNotFound, "Device 'x' was not found."));

        RemovedTargetRunFailure.Of(failure).Should().Be(new RemovedTargetRunFailure.Reason("Device 'x' was not found.", "read-power"));
    }

    [Fact]
    public void A_removed_helper_or_a_device_the_service_cannot_find_is_known_too()
    {
        RemovedTargetRunFailure.Of(new InvalidOperationException("outer", new HelperNotFoundDomainException())).Should().NotBeNull();
        RemovedTargetRunFailure.Of(new Reeve.Application.Devices.DeviceNotFoundException(Guid.NewGuid())).Should().NotBeNull();
    }

    [Fact]
    public void A_scene_whose_every_target_device_was_removed_is_a_removed_target_failure_and_a_partly_removed_one_is_not()
    {
        RemovedTargetRunFailure.Of(new WorkflowNodeExecutionException("Node failed.", "scene", "ActivateScene",
            OfflineTargetRunFailureTests.Scene(SkippedSceneActionReason.DeviceNotFound, SkippedSceneActionReason.DeviceNotFound)))
            .Should().NotBeNull();
        RemovedTargetRunFailure.Of(OfflineTargetRunFailureTests.Scene(SkippedSceneActionReason.DeviceNotFound, SkippedSceneActionReason.DeviceAccessDenied))
            .Should().BeNull();
    }

    [Fact]
    public void Any_other_failure_stays_an_error()
    {
        RemovedTargetRunFailure.Of(new WorkflowNodeExecutionException("Node failed.", "n", "SetProperty",
            new DeviceTargetException(WorkflowDeviceTargetCodes.PropertyTypeMismatch, "Wrong type."))).Should().BeNull();
        RemovedTargetRunFailure.Of(new InvalidOperationException("boom")).Should().BeNull();
    }
}
