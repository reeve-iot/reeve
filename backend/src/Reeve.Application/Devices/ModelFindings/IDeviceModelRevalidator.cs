namespace Reeve.Application.Devices.ModelFindings;

public interface IDeviceModelRevalidator
{
    Task RevalidateDeviceAsync(Guid deviceId, RevalidationMode mode, Guid? modelEventId,
        IReadOnlySet<string>? changedKeys, CancellationToken cancellationToken);
    Task RevalidateObjectAsync(string objectType, Guid objectId, CancellationToken cancellationToken);

    Task RevalidateCallersOfWorkflowAsync(Guid workflowId, CancellationToken cancellationToken);

    Task ReapplyBlockingAsync(Guid workflowId, CancellationToken cancellationToken);
}
