using Reeve.Contracts;

namespace Reeve.Application.Workloads;

public interface IWorkloadObservationDiagnostics
{
    Task<IReadOnlyList<WorkloadObservationDiagnosticsResponse>> GetForDeviceSourceAsync(
        Guid deviceSourceId, CancellationToken cancellationToken);
}
