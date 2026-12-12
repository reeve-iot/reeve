using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Versioning;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls;

internal static class PluginHolderCallDoubles
{
    public static PluginHolderCalls Unused() => new HolderCallRig("unused-replica").Calls;
}

internal sealed class HolderCallRig
{
    public HolderCallRig(string replicaId = "replica-a")
    {
        ReplicaId = replicaId;
        Relay.Local.Returns(new ReplicaProcess(replicaId, Guid.NewGuid()));
        Calls = new PluginHolderCalls(
            Leases,
            Holders,
            Relay,
            new PluginHolderCallBudget(Options.Create(Gateway), Options.Create(Cluster)),
            new Lazy<IPluginInstanceManager>(Plugins),
            NullLogger<PluginHolderCalls>.Instance);
    }

    public string ReplicaId { get; }

    public PluginConnectionLeases Leases { get; } = new();

    public IPluginLeaseHolderLookup Holders { get; } = Substitute.For<IPluginLeaseHolderLookup>();

    public IReplicaRequestRelay Relay { get; } = Substitute.For<IReplicaRequestRelay>();

    public IPluginInstanceManager Plugins { get; } = Substitute.For<IPluginInstanceManager>();

    public WorkloadGatewayOptions Gateway { get; } = new() { CommandTimeoutSeconds = 30 };

    public ClusterOptions Cluster { get; } = new() { ActionTimeBudget = TimeSpan.FromSeconds(55) };

    public PluginHolderCalls Calls { get; }

    public IInputPlugin Run(string pluginTypeId, Guid instanceId)
    {
        var plugin = Substitute.For<IInputPlugin>();
        Plugins.GetInputPlugin(instanceId).Returns(plugin);
        Plugins.IsInstanceRunning(instanceId).Returns(true);
        Plugins.GetPluginTypeId(instanceId).Returns(pluginTypeId);
        return plugin;
    }

    public HeldLease Hold(string pluginTypeId, Guid instanceId, string resourceId)
    {
        var lease = new HeldLease(PluginHolderCalls.LeaseKey(pluginTypeId, instanceId, resourceId));
        Leases.Track(lease.Mutex.Key, lease.Mutex);
        return lease;
    }

    public void HolderIs(string? replicaId) =>
        Holders.FindHolderReplicaAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(replicaId);

    public void RelayAnswers(ReplicaRelayOutcome outcome) =>
        Relay.SendToReplicaAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>())
            .Returns(outcome);

    public void RelayDeliversTo(HolderCallRig holder) =>
        Relay.SendToReplicaAsync(holder.ReplicaId, PluginHolderCallWire.Kind, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>())
            .Returns(async call => (ReplicaRelayOutcome)new ReplicaRelayOutcome.Answered(
                await holder.Calls.HandleAsync(call.ArgAt<string>(2), call.ArgAt<CancellationToken>(5))));

    public IEnumerable<NSubstitute.Core.ICall> Sends() =>
        Relay.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IReplicaRequestRelay.SendToReplicaAsync));
}

internal sealed class HeldLease
{
    private readonly CancellationTokenSource lost = new();

    public HeldLease(string key)
    {
        Mutex = Substitute.For<IClusterMutex>();
        Mutex.Key.Returns(key);
        Mutex.Lost.Returns(lost.Token);
        Mutex.IsValidAsync(Arg.Any<CancellationToken>()).Returns(true);
    }

    public IClusterMutex Mutex { get; }

    public void Lose() => lost.Cancel();

    public void Expire() => Mutex.IsValidAsync(Arg.Any<CancellationToken>()).Returns(false);
}
