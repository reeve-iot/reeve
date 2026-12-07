using Reeve.Contracts.Workloads;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.Preview;

public interface IWorkloadInstallPreviewService
{
    Task<WorkloadConsentPreviewResponse> GetConsentPreviewAsync(
        Guid repositoryId,
        string version,
        IReadOnlyDictionary<string, string?>? parameters,
        WorkloadProviderId? provider = null,
        CancellationToken cancellationToken = default);

    Task<WorkloadPreflightPreviewResponse> GetPreflightAsync(
        Guid repositoryId,
        string version,
        WorkloadProviderId provider,
        IReadOnlyDictionary<string, string?>? parameters,
        CancellationToken cancellationToken = default);
}
