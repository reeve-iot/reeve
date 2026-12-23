#pragma warning disable RWMACHINE001
using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal interface IWorkflowBlockPools
{
    bool Serves(string pluginTypeId);
}

internal sealed class WorkflowBlockPools(IPoolAssignments assignments, GrainPoolCallers callers) : IWorkflowBlockPools
{
    public bool Serves(string pluginTypeId) =>
        assignments.PoolOf(pluginTypeId) is { } poolId && callers.For(poolId).IsConnected;
}

internal sealed class WorkflowRunEligibility(
    ReplicaEligibility replica, IWorkflowBlocks blocks, IWorkflowBlockPools pools, IHostApplicationLifetime lifetime)
    : IMachineRunEligibility
{
    public bool HostEligible => replica.IsEligible && !lifetime.ApplicationStopping.IsCancellationRequested;

    public ValueTask<MachineEligibility> CheckAsync(string blockTypeId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Answer(blockTypeId));

    private MachineEligibility Answer(string blockTypeId)
    {
        if (!HostEligible)
        {
            return new MachineEligibility.HostIneligible();
        }

        return blocks.Find(blockTypeId) switch
        {
            null => new MachineEligibility.BlockUnavailable(),
            PooledWorkflowBlockFactory pooled when !pools.Serves(pooled.OwnerPluginTypeId) => new MachineEligibility.BlockUnavailable(),
            _ => new MachineEligibility.Eligible(),
        };
    }
}
