using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Plugins.Cluster.HolderCalls;

internal sealed class PluginHolderCallBudget(IOptions<WorkloadGatewayOptions> gateway, IOptions<ClusterOptions> cluster)
{
    internal static readonly TimeSpan TakeBound = TimeSpan.FromSeconds(5);

    internal static readonly TimeSpan MinimumActionTimeBudget = ClusterAskReplicaRequestRelay.AskShare + TimeSpan.FromSeconds(1);

    public TimeSpan Answer
    {
        get
        {
            var command = gateway.Value.CommandTimeout;
            if (cluster.Value.ActionTimeBudget is not { } action) return command;

            var inside = action - ClusterAskReplicaRequestRelay.AskShare;
            return command < inside ? command : inside;
        }
    }

    public TimeSpan Take => Answer < TakeBound ? Answer : TakeBound;
}
