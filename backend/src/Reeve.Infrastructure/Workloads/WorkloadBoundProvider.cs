using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Workloads;

public static class WorkloadBoundProvider
{
    public static WorkloadProviderId? Of(IEnumerable<WorkloadInstance> rows)
        => rows.Select(row => row.Provider).FirstOrDefault(provider => provider is not null);
}
