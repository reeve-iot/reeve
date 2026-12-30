using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Application.Workloads;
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

public sealed class ApplicationWorkloadLocator(IServiceScopeFactory scopeFactory, IConfigView<DeploymentState> deployments)
    : IApplicationWorkloadLocator
{
    public Guid? Known(string typeId, string workloadId) =>
        deployments.TryGet() is { } deployment ? Current(deployment, typeId, workloadId) : null;

    public async ValueTask<Guid?> FindAsync(string typeId, string workloadId, CancellationToken cancellationToken) =>
        deployments.TryGet() is { } deployment
            ? Current(deployment, typeId, workloadId)
            : await ReadCurrentAsync(typeId, workloadId, cancellationToken).ConfigureAwait(false);

    public async ValueTask<bool> IsCurrentAsync(
        Guid workloadInstanceId, string typeId, string workloadId, CancellationToken cancellationToken)
    {
        if (deployments.TryGet()?.Workload(workloadInstanceId) is { } remembered)
        {
            return string.Equals(remembered.GroupId, typeId, StringComparison.Ordinal)
                && Known(typeId, workloadId) == workloadInstanceId;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>()
            .GetByIdAsync(workloadInstanceId, cancellationToken).ConfigureAwait(false);
        return string.Equals(row?.GroupId, typeId, StringComparison.Ordinal)
            && await ReadCurrentAsync(typeId, workloadId, cancellationToken).ConfigureAwait(false) == workloadInstanceId;
    }

    private static Guid? Current(DeploymentState deployment, string typeId, string workloadId) =>
        deployment.ApplicationOfType(typeId) is { } application
            ? deployment.WorkloadsOf(application.Id)
                .FirstOrDefault(row => row.WorkloadId == workloadId && row.State != WorkloadInstanceState.Terminating)?.Id
            : null;

    private async ValueTask<Guid?> ReadCurrentAsync(string typeId, string workloadId, CancellationToken cancellationToken)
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
        return row is null || row.State == WorkloadInstanceState.Terminating ? null : row.Id;
    }
}
