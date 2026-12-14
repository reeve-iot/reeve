using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Applications;

public interface IApplicationWorkloadLocator
{
    ValueTask<Guid?> FindAsync(string typeId, string workloadId, CancellationToken cancellationToken);

    ValueTask<bool> IsWorkloadOfAsync(Guid workloadInstanceId, string typeId, CancellationToken cancellationToken);
}

public sealed class ApplicationWorkloadLocator(IServiceScopeFactory scopeFactory) : IApplicationWorkloadLocator
{
    private readonly ConcurrentDictionary<Guid, string> groupOfRow = new();

    public async ValueTask<Guid?> FindAsync(string typeId, string workloadId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var applicationId = await db.WorkloadApplications.AsNoTracking()
            .Where(application => application.TypeId == typeId)
            .OrderBy(application => application.CreatedAtUtc)
            .Select(application => (Guid?)application.Id)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (applicationId is not { } id)
        {
            return null;
        }

        var row = await scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>()
            .GetByWorkloadAsync(id, workloadId, cancellationToken).ConfigureAwait(false);
        return row is null || row.State == WorkloadInstanceState.Terminating ? null : row.Id;
    }

    public async ValueTask<bool> IsWorkloadOfAsync(Guid workloadInstanceId, string typeId, CancellationToken cancellationToken)
    {
        if (!groupOfRow.TryGetValue(workloadInstanceId, out var groupId))
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var row = await scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>()
                .GetByIdAsync(workloadInstanceId, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                return false;
            }

            groupId = groupOfRow.GetOrAdd(workloadInstanceId, row.GroupId);
        }

        return string.Equals(groupId, typeId, StringComparison.Ordinal);
    }
}
