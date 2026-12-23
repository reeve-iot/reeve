using Reeve.Application.Devices;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Blocks;

namespace Reeve.Infrastructure.Automations;

internal enum RunFailureTarget
{
    Other,
    Removed,
    Offline,
}

internal static class RunFailureTargets
{
    public static RunFailureTarget Of(string code, string? exceptionType, string message)
    {
        if (code == WorkflowDeviceTargetCodes.DeviceNotFound
            || exceptionType is nameof(DeviceNotFoundException) or nameof(HelperNotFoundDomainException))
        {
            return RunFailureTarget.Removed;
        }

        if (code == WorkflowDeviceTargetCodes.DeviceOffline || exceptionType == nameof(DeviceOfflineCommandException))
        {
            return RunFailureTarget.Offline;
        }

        return code == SceneNotDeliveredException.NothingDelivered || exceptionType == nameof(SceneNotDeliveredException)
            ? OfScene(message)
            : RunFailureTarget.Other;
    }

    private static RunFailureTarget OfScene(string message)
    {
        var skipped = SceneNotDeliveredException.ReasonsIn(message);
        if (SceneNotDeliveredException.AreAllRemoved(skipped))
        {
            return RunFailureTarget.Removed;
        }

        return SceneNotDeliveredException.AreAllOffline(skipped) ? RunFailureTarget.Offline : RunFailureTarget.Other;
    }
}
