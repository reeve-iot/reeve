using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

public sealed class PooledLeaseEndToEndTests
{
    [Fact]
    public async Task A_pooled_plugin_acquires_its_connection_lease_and_the_backend_holds_the_slot()
    {
        await using var cluster = new LeaseCluster();
        var backend = await cluster.AddReplicaAsync("backend-a");
        var instance = await backend.StartInstanceAsync(Guid.NewGuid(), backend.NewProbe());

        await instance.Probe.WaitForAsync("acquired", "the plugin to acquire its connection lease");

        var replica = await backend.ReplicaAsync();
        cluster.Slots.ValidRows(instance.LeaseKey).Should().Be(1);
        backend.PooledLeases.HeldBy(backend.BindingOf(instance, replica)).Should().Be(1);
        cluster.Slots.Acquires.Should().ContainSingle(call => call.Key == instance.LeaseKey && call.Limit == 1);
    }

    [Fact]
    public async Task A_lease_lost_at_a_fence_reaches_the_plugin_which_releases_it()
    {
        await using var cluster = new LeaseCluster();
        var backend = await cluster.AddReplicaAsync("backend-a");
        var instance = await backend.StartInstanceAsync(Guid.NewGuid(), backend.NewProbe());
        await instance.Probe.WaitForAsync("acquired", "the plugin to acquire its connection lease");

        backend.Phase.Set(ReplicaPhase.Fencing);

        await instance.Probe.WaitForAsync("released", "the plugin to release the lease it was told is lost");
        instance.Probe.Lines().Should().StartWith(["acquired", "lost", "released"]);
        cluster.Slots.ValidRows(instance.LeaseKey).Should().Be(0);
    }

    [Fact]
    public async Task Killing_the_pool_process_frees_the_slot_only_after_the_process_has_exited()
    {
        await using var cluster = new LeaseCluster();
        var backend = await cluster.AddReplicaAsync("backend-a");
        var instance = await backend.StartInstanceAsync(Guid.NewGuid(), backend.NewProbe());
        await instance.Probe.WaitForAsync("acquired", "the plugin to acquire its connection lease");
        var replica = await backend.ReplicaAsync();

        using (var child = Process.GetProcessById(replica.ProcessId))
        {
            child.Kill();
        }

        await cluster.Observed.WhenReleasedAsync(instance.LeaseKey);
        var release = cluster.Observed.Events.Single(slot => slot.Kind == "release" && slot.Key == instance.LeaseKey);
        release.ExitedProcessIds.Should().Contain(replica.ProcessId, "the slot is released only once the pool process is gone");
        cluster.Slots.ValidRows(instance.LeaseKey).Should().Be(0);
    }

    [Fact]
    public async Task A_pool_that_stops_reading_is_abandoned_when_its_lease_is_lost()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the pool process is stopped with SIGSTOP");
        await using var cluster = new LeaseCluster();
        var backend = await cluster.AddReplicaAsync("backend-a");
        var instance = await backend.StartInstanceAsync(Guid.NewGuid(), backend.NewProbe());
        await instance.Probe.WaitForAsync("acquired", "the plugin to acquire its connection lease");
        var stopped = await backend.ReplicaAsync();
        var lossDeadlines = cluster.Time.CreatedCount(TimeSpan.FromSeconds(2));
        var restartDelays = cluster.Time.CreatedCount(LeaseReplica.RestartDelay);
        Signal("STOP", stopped.ProcessId);
        try
        {
            backend.Phase.Set(ReplicaPhase.Fencing);
            await cluster.Time.WaitForTimerAsync(TimeSpan.FromSeconds(2), lossDeadlines + 1);
            cluster.Slots.ValidRows(instance.LeaseKey).Should().Be(1, "the lease is not released while the pool may still act on it");

            await cluster.AdvanceAsync(TimeSpan.FromSeconds(2));
            await cluster.Observed.WhenReleasedAsync(instance.LeaseKey);

            var release = cluster.Observed.Events.Single(slot => slot.Kind == "release" && slot.Key == instance.LeaseKey);
            release.ExitedProcessIds.Should().Contain(stopped.ProcessId);
            backend.Supervisor.Find(stopped.ReplicaId).Should().BeNull();
            backend.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Error && entry.Message.Contains("is abandoned: it did not acknowledge a lost connection lease"));

            await cluster.Time.WaitForTimerAsync(LeaseReplica.RestartDelay, restartDelays + 1);
            await cluster.AdvanceAsync(LeaseReplica.RestartDelay);
            var next = await backend.ReplicaAsync();
            next.ReplicaId.Should().NotBe(stopped.ReplicaId);
            next.ProcessId.Should().NotBe(stopped.ProcessId);
        }
        finally
        {
            Signal("KILL", stopped.ProcessId);
        }
    }

    [Fact]
    public async Task A_peer_acquires_the_resource_after_the_holders_pool_is_gone()
    {
        await using var cluster = new LeaseCluster();
        var holder = await cluster.AddReplicaAsync("backend-a");
        var peer = await cluster.AddReplicaAsync("backend-b");
        var instanceId = Guid.NewGuid();
        var held = await holder.StartInstanceAsync(instanceId, holder.NewProbe());
        await held.Probe.WaitForAsync("acquired", "the holder's plugin to acquire its connection lease");
        var waiting = await peer.StartInstanceAsync(instanceId, peer.NewProbe());
        await cluster.Observed.WhenAttemptedAsync(held.LeaseKey, 2);
        waiting.Probe.Lines().Should().NotContain("acquired", "the slot table lets one holder in");
        var holderPool = await holder.ReplicaAsync();

        using (var child = Process.GetProcessById(holderPool.ProcessId))
        {
            child.Kill();
        }

        await waiting.Probe.WaitForAsync("acquired", "the peer's plugin to acquire the lease the holder's pool left");
        var events = cluster.Observed.Events;
        var released = events.First(slot => slot.Kind == "release" && slot.Key == held.LeaseKey);
        var regranted = events.Last(slot => slot.Kind == "acquire" && slot.Key == held.LeaseKey && slot.Outcome == "Acquired");
        released.Sequence.Should().BeLessThan(regranted.Sequence);
        released.ExitedProcessIds.Should().Contain(holderPool.ProcessId);
        cluster.Slots.ValidRows(held.LeaseKey).Should().Be(1);
    }

    [Fact]
    public async Task Stopping_the_instance_releases_a_lease_the_plugin_never_disposed()
    {
        await using var cluster = new LeaseCluster();
        var backend = await cluster.AddReplicaAsync("backend-a");
        var instance = await backend.StartInstanceAsync(Guid.NewGuid(), backend.NewProbe());
        await instance.Probe.WaitForAsync("acquired", "the plugin to acquire its connection lease");

        await backend.StopInstanceAsync(instance);

        await cluster.Observed.WhenReleasedAsync(instance.LeaseKey);
        cluster.Slots.ValidRows(instance.LeaseKey).Should().Be(0);
        instance.Probe.Lines().Should().Equal("acquired");
    }

    [Fact]
    public async Task A_restarted_instance_acquires_its_resource_again()
    {
        await using var cluster = new LeaseCluster();
        var backend = await cluster.AddReplicaAsync("backend-a");
        var instanceId = Guid.NewGuid();
        var probe = backend.NewProbe();
        var first = await backend.StartInstanceAsync(instanceId, probe);
        await probe.WaitForAsync("acquired", "the first run to acquire its connection lease");
        await backend.StopInstanceAsync(first);

        await backend.StartInstanceAsync(instanceId, probe);

        await probe.WaitForAsync("acquired", "the restarted run to acquire its connection lease", 2);
        cluster.Slots.ValidRows(first.LeaseKey).Should().Be(1);
    }

    private static void Signal(string signal, int processId)
    {
        using var kill = Process.Start(new ProcessStartInfo("kill", $"-{signal} {processId}") { UseShellExecute = false })!;
        kill.WaitForExit();
        if (kill.ExitCode != 0 && signal != "KILL")
        {
            throw new InvalidOperationException($"kill -{signal} {processId} exited with {kill.ExitCode}.");
        }
    }
}
