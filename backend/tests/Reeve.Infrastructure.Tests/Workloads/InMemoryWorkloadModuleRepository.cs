using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Tests.Workloads;

internal sealed class InMemoryWorkloadModuleRepository : IWorkloadGroupRepository
{
    private readonly List<WorkloadGroup> rows = [];

    public IReadOnlyList<WorkloadGroup> Rows => rows;

    public WorkloadGroup Seed(string moduleId, string sourceKey, string? installedVersion)
    {
        var row = WorkloadGroup.Record(moduleId, sourceKey, installedVersion, DateTimeOffset.UnixEpoch);
        rows.Add(row);
        return row;
    }

    public Task<WorkloadGroup?> GetAsync(string moduleId, CancellationToken cancellationToken = default)
        => Task.FromResult(rows.Find(row => row.IsGroup(moduleId)));

    public Task<bool> TryAddAsync(WorkloadGroup module, CancellationToken cancellationToken = default)
    {
        if (rows.Exists(row => row.IsGroup(module.GroupId)))
        {
            return Task.FromResult(false);
        }

        rows.Add(module);
        return Task.FromResult(true);
    }

    public Task UpdateAsync(WorkloadGroup module, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
