using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

public sealed class PooledHolderCallEndToEndTests
{
    private const string HolderCallKind = "plugin.holder-call";

    [Fact]
    public async Task A_command_sent_from_the_other_replica_runs_in_the_holders_pool()
    {
        await using var cluster = new LeaseCluster();
        var (holder, other) = await TwoReplicasAsync(cluster);

        await other.Instance.Input.SendDeviceCommandAsync("dev-7", "relay", "\"run\"", CancellationToken.None).GuardedAsync("the command to reach the holder");

        holder.Instance.Probe.Lines().Should().Contain("command:dev-7");
        other.Instance.Probe.Lines().Should().Contain("relayed").And.NotContain("command:dev-7");
        other.Replica.Relayed.Should().ContainSingle().Which.Should().Be((holder.Replica.Name, HolderCallKind));
    }

    [Fact]
    public async Task A_command_sent_on_the_holder_runs_in_its_own_pool_without_the_relay()
    {
        await using var cluster = new LeaseCluster();
        var (holder, other) = await TwoReplicasAsync(cluster);
        var askedBefore = GetInputPluginCalls(holder.Replica);

        await holder.Instance.Input.SendDeviceCommandAsync("dev-8", "relay", "\"run\"", CancellationToken.None).GuardedAsync("the command to run in the holder's pool");

        holder.Instance.Probe.Lines().Should().Contain("command:dev-8").And.Contain("relayed");
        holder.Replica.Relayed.Should().BeEmpty();
        holder.Replica.Lookups.Should().Be(0, "the pool that owns the resource asks nobody");
        GetInputPluginCalls(holder.Replica).Should().Be(askedBefore, "the holder's backend is never asked to run a call its own pool runs");
        other.Replica.Relayed.Should().BeEmpty();
    }

    [Fact]
    public async Task The_holder_refuses_to_forward_again()
    {
        await using var cluster = new LeaseCluster();
        var (holder, other) = await TwoReplicasAsync(cluster);

        var failure = await Assert.ThrowsAsync<PluginHolderCallFailedException>(() =>
            other.Instance.Ownership.SendDeviceCommandToHolderAsync(LeaseCluster.Resource, "dev-9", "relay", "\"relay\"", CancellationToken.None).GuardedAsync("the holder to refuse the second hop"));

        failure.ReasonCode.Should().Be("forwarded-again");
        failure.ResourceId.Should().Be(LeaseCluster.Resource);
        await holder.Instance.Probe.WaitForAsync(nameof(PluginHolderUnavailableException), "the holder's plugin to record the refused second hop");
    }

    [Fact]
    public async Task A_refused_second_hop_reaches_the_sending_pool_as_a_failed_holder_call()
    {
        await using var cluster = new LeaseCluster();
        var (holder, other) = await TwoReplicasAsync(cluster);

        await Assert.ThrowsAsync<PooledPluginCallException>(() =>
            other.Instance.Input.SendDeviceCommandAsync("dev-10", "relay", "\"relay\"", CancellationToken.None).GuardedAsync("the refused second hop to come back to the sending pool"));

        await other.Instance.Probe.WaitForAsync(nameof(PluginHolderCallFailedException), "the sending plugin to record the failed holder call");
        await other.Instance.Probe.WaitForAsync("reason:forwarded-again", "the sending plugin to record the reason code");
        await holder.Instance.Probe.WaitForAsync(nameof(PluginHolderUnavailableException), "the holder's plugin to record the refused second hop");
    }

    [Fact]
    public async Task A_resync_reaches_the_holder()
    {
        await using var cluster = new LeaseCluster();
        var (holder, other) = await TwoReplicasAsync(cluster);

        await other.Instance.Ownership.TriggerResyncOnHolderAsync(LeaseCluster.Resource, CancellationToken.None).GuardedAsync("the resync to reach the holder");

        holder.Instance.Probe.Lines().Should().Contain("resync");
        other.Instance.Probe.Lines().Should().NotContain("resync");
    }

    private static async Task<(Side Holder, Side Other)> TwoReplicasAsync(LeaseCluster cluster)
    {
        var holder = await cluster.AddReplicaAsync("backend-a");
        var other = await cluster.AddReplicaAsync("backend-b");
        var instanceId = Guid.NewGuid();
        var held = await holder.StartInstanceAsync(instanceId, holder.NewProbe());
        await held.Probe.WaitForAsync("acquired", "the holder's plugin to acquire its connection lease");
        var waiting = await other.StartInstanceAsync(instanceId, other.NewProbe());
        await cluster.Observed.WhenAttemptedAsync(held.LeaseKey, 2);
        return (new Side(holder, held), new Side(other, waiting));
    }

    private static int GetInputPluginCalls(LeaseReplica replica) =>
        replica.Manager.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IPluginInstanceManager.GetInputPlugin));

    private sealed record Side(LeaseReplica Replica, LeaseInstance Instance);
}
