using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Applications;

public interface IApplicationWorkloadLocator
{
    Guid? Known(string typeId, string workloadId);

    ValueTask<Guid?> FindAsync(string typeId, string workloadId, CancellationToken cancellationToken);

    ValueTask<bool> IsCurrentAsync(Guid workloadInstanceId, string typeId, string workloadId, CancellationToken cancellationToken);
}

public sealed class ApplicationWorkloadLocator(IServiceScopeFactory scopeFactory) : IApplicationWorkloadLocator
{
    private readonly ConcurrentDictionary<Guid, string> groupOfRow = new();
    private readonly ConcurrentDictionary<(string TypeId, string WorkloadId), Guid> current = new();

    public Guid? Known(string typeId, string workloadId)
        => current.TryGetValue((typeId, workloadId), out var id) ? id : null;

    public async ValueTask<Guid?> FindAsync(string typeId, string workloadId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var applicationId = await db.WorkloadApplications.AsNoTracking()
            .Where(application => application.TypeId == typeId)
            .OrderBy(application => application.CreatedAtUtc)
            .Select(application => (Guid?)application.Id)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var row = applicationId is { } id
            ? await scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>()
                .GetByWorkloadAsync(id, workloadId, cancellationToken).ConfigureAwait(false)
            : null;
        if (row is null || row.State == WorkloadInstanceState.Terminating)
        {
            current.TryRemove((typeId, workloadId), out _);
            return null;
        }

        current[(typeId, workloadId)] = row.Id;
        return row.Id;
    }

    public async ValueTask<bool> IsCurrentAsync(
        Guid workloadInstanceId, string typeId, string workloadId, CancellationToken cancellationToken)
    {
        if (!string.Equals(await GroupOfAsync(workloadInstanceId, cancellationToken).ConfigureAwait(false), typeId, StringComparison.Ordinal))
        {
            return false;
        }

        return Known(typeId, workloadId) == workloadInstanceId
            || await FindAsync(typeId, workloadId, cancellationToken).ConfigureAwait(false) == workloadInstanceId;
    }

    private async ValueTask<string?> GroupOfAsync(Guid workloadInstanceId, CancellationToken cancellationToken)
    {
        if (groupOfRow.TryGetValue(workloadInstanceId, out var groupId))
        {
            return groupId;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>()
            .GetByIdAsync(workloadInstanceId, cancellationToken).ConfigureAwait(false);
        return row is null ? null : groupOfRow.GetOrAdd(workloadInstanceId, row.GroupId);
    }
}
