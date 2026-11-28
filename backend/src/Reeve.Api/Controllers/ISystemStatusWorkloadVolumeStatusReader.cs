using Reeve.Workloads.Abstractions;

namespace Reeve.Api.Controllers;

/// <summary>Reads one workload instance's live volume status for the system-status projection.</summary>
/// <remarks>Calls can share a scoped DbContext, so callers must not start a read while another is still running.</remarks>
public interface ISystemStatusWorkloadVolumeStatusReader
{
    Task<WorkloadVolumeStatusResult?> ReadVolumeStatusAsync(Guid instanceId, CancellationToken cancellationToken = default);
}

internal sealed class SystemStatusWorkloadVolumeStatusReader(IWorkloadVolumeStatusReader reader)
    : ISystemStatusWorkloadVolumeStatusReader
{
    public Task<WorkloadVolumeStatusResult?> ReadVolumeStatusAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        reader.ReadVolumeStatusAsync(instanceId, cancellationToken);
}
