using AwesomeAssertions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class RunFailureTargetsTests
{
    [Fact]
    public void A_removed_device_or_helper_is_a_removed_target()
    {
        Of(WorkflowDeviceTargetCodes.DeviceNotFound, new InvalidOperationException("x")).Should().Be(RunFailureTarget.Removed);
        Of("block.failed", new HelperNotFoundDomainException()).Should().Be(RunFailureTarget.Removed);
        Of("block.failed", new DeviceNotFoundException(Guid.NewGuid())).Should().Be(RunFailureTarget.Removed);
    }

    [Fact]
    public void An_offline_device_is_an_offline_target()
    {
        Of(WorkflowDeviceTargetCodes.DeviceOffline, new InvalidOperationException("x")).Should().Be(RunFailureTarget.Offline);
        Of("block.failed", new DeviceOfflineCommandException()).Should().Be(RunFailureTarget.Offline);
    }

    [Theory]
    [InlineData(SkippedSceneActionReason.DeviceNotFound, SkippedSceneActionReason.DeviceNotFound, nameof(RunFailureTarget.Removed))]
    [InlineData(SkippedSceneActionReason.DeviceOffline, SkippedSceneActionReason.DeviceTimeout, nameof(RunFailureTarget.Offline))]
    [InlineData(SkippedSceneActionReason.DeviceNotFound, SkippedSceneActionReason.DeviceAccessDenied, nameof(RunFailureTarget.Other))]
    [InlineData(SkippedSceneActionReason.DeviceOffline, SkippedSceneActionReason.DeviceAccessDenied, nameof(RunFailureTarget.Other))]
    [InlineData(SkippedSceneActionReason.ValidationRejected, SkippedSceneActionReason.ValidationRejected, nameof(RunFailureTarget.Other))]
    public void A_scene_that_reached_no_device_is_told_apart_by_the_reasons_in_its_message(
        SkippedSceneActionReason first, SkippedSceneActionReason second, string target)
    {
        var scene = new SceneNotDeliveredException(Guid.NewGuid(),
            [.. new[] { first, second }.Select(reason => new SkippedSceneAction(Guid.NewGuid(), "light.isOn", reason, null))]);

        Of(SceneNotDeliveredException.NothingDelivered, scene).Should().Be(Enum.Parse<RunFailureTarget>(target));
    }

    [Fact]
    public void Any_other_failure_stays_an_error()
    {
        Of(WorkflowDeviceTargetCodes.PropertyTypeMismatch, new InvalidOperationException("boom")).Should().Be(RunFailureTarget.Other);
    }

    private static RunFailureTarget Of(string code, Exception exception) =>
        RunFailureTargets.Of(code, exception.GetType().Name, exception.Message);
}
