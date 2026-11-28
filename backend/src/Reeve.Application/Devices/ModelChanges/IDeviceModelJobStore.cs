using Reeve.Domain.Entities;

namespace Reeve.Application.Devices.ModelChanges;

public interface IDeviceModelJobStore
{
    Task EnqueueRevalidateAsync(Guid deviceId, Guid? modelEventId, IReadOnlySet<string>? changedKeys, CancellationToken cancellationToken);
    Task EnqueueRevalidateInTransactionAsync(Guid deviceId, Guid? modelEventId, IReadOnlySet<string>? changedKeys, CancellationToken cancellationToken);
    Task EnqueueSettleAsync(Guid deviceId, CancellationToken cancellationToken);
    Task EnqueueSettleInTransactionAsync(Guid deviceId, CancellationToken cancellationToken);
    Task EnqueueCollapseInTransactionAsync(Guid sourceId, Guid deviceId, string options, CancellationToken cancellationToken);
    Task<DeviceModelJob> EnqueueRedescribeAsync(Guid sourceId, Guid deviceId, string options, Guid requesterId,
        TimeSpan deadlineAfter, CancellationToken cancellationToken);
    Task<DeviceModelJob?> TryClaimAsync(string workerId, TimeSpan lease, CancellationToken cancellationToken);
    Task<int> FailExpiredRedescribeAsync(CancellationToken cancellationToken);
    Task<bool> RenewLeaseAsync(Guid jobId, string workerId, TimeSpan lease, CancellationToken cancellationToken);
    Task<bool> TryCompleteAsync(Guid jobId, string workerId, string state, string? reason, Guid? modelEventId, CancellationToken cancellationToken);
    Task<bool> TryCompleteRedescribeAsync(Guid jobId, string state, string? reason, Guid? modelEventId, CancellationToken cancellationToken);
    Task<bool> SetRedescribeRetryReasonAsync(Guid jobId, string workerId, string reason, CancellationToken cancellationToken);
    Task<DeviceModelJobRetryOutcome> ScheduleRetryAsync(Guid jobId, string workerId, TimeSpan delay, CancellationToken cancellationToken);
    Task<bool> ReleaseClaimAsync(Guid jobId, string workerId, CancellationToken cancellationToken);
    Task<int> DeleteExpiredAsync(TimeSpan retention, CancellationToken cancellationToken);
    Task<int> RecoverOnStartupAsync(string workerPrefix, bool clustered, CancellationToken cancellationToken);
    Task<TimeSpan?> GetNextWakeDelayAsync(CancellationToken cancellationToken);
    Task<DeviceModelJobRead?> ReadWithRevalidationAsync(Guid jobId, CancellationToken cancellationToken);
}

public enum DeviceModelJobRetryOutcome { NotOwned, Requeued, Merged }

public sealed record DeviceModelJobRead(DeviceModelJob Job, DeviceModelJob? RevalidationJob);

public interface IDeviceModelJobSignal
{
    void Pulse();
    Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

public interface IDeviceModelCollapseHandler
{
    Task<Guid?> HandleAsync(DeviceModelJob job, CancellationToken cancellationToken);
}

public interface IDeviceModelRedescribeHandler
{
    Task HandleAsync(DeviceModelJob job, CancellationToken cancellationToken);
}
