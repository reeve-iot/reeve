using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Automations.Placement;

public abstract record WorkflowRunPlacement
{
    private WorkflowRunPlacement()
    {
    }

    public static WorkflowRunPlacement Here { get; } = new AtThisReplica();

    public sealed record AtThisReplica : WorkflowRunPlacement;

    public sealed record PoolHost(IReadOnlyList<string> Pools) : WorkflowRunPlacement
    {
        public OwnerKey Key => PoolHostKey.Of(Pools[0]);
    }
}

public interface IWorkflowRunPlacement
{
    Task<WorkflowRunPlacement> ForWorkflowAsync(Guid workflowId, CancellationToken cancellationToken);

    bool HostsAll(IReadOnlyList<string> pools);
}

internal sealed class WorkflowRunPlacementService(
    IServiceScopeFactory scopes,
    IOwnershipCoordinationMode coordination,
    Func<string, string?> blockOwnerOf,
    IPoolHostRule rule,
    Func<string, bool> publishesPool) : IWorkflowRunPlacement
{
    private readonly WorkflowVersionBlockWalk walk = new();

    public async Task<WorkflowRunPlacement> ForWorkflowAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        if (!coordination.IsClustered)
            return WorkflowRunPlacement.Here;

        await using var scope = scopes.CreateAsyncScope();
        var workflowDb = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var currentVersionId = await workflowDb.Workflows.AsNoTracking()
            .Where(workflow => workflow.Id == workflowId)
            .Select(workflow => workflow.CurrentVersionId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (currentVersionId is not { } versionId)
            return WorkflowRunPlacement.Here;

        return Of(await walk.CollectAsync(workflowDb, versionId, cancellationToken).ConfigureAwait(false));
    }

    public bool HostsAll(IReadOnlyList<string> pools) => pools.Count > 0 && pools.All(publishesPool);

    internal WorkflowRunPlacement Of(IEnumerable<string> blockTypeIds)
    {
        var pools = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var blockTypeId in blockTypeIds)
        {
            if (blockOwnerOf(blockTypeId) is not { } pluginTypeId || rule.PoolOf(pluginTypeId) is not { } poolId)
                continue;
            if (!rule.Holds(poolId))
                return WorkflowRunPlacement.Here;
            pools.Add(poolId);
        }

        return pools.Count == 0 ? WorkflowRunPlacement.Here : new WorkflowRunPlacement.PoolHost([.. pools]);
    }
}
