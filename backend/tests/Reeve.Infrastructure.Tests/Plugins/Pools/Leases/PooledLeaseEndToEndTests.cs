using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Leases;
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
        var probe = backend.NewProbe();
        var gate = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release.gate");
        var instance = await backend.StartInstanceAsync(Guid.NewGuid(), probe, holdRelease: gate);
        await instance.Probe.WaitForAsync("acquired", "the plugin to acquire its connection lease");
        var replica = await backend.ReplicaAsync();

        var windows = cluster.Time.CreatedCount(PooledLeaseLimits.LossBatchWindow);
        backend.Phase.Set(ReplicaPhase.Fencing);
        await cluster.Time.WaitForTimerAsync(PooledLeaseLimits.LossBatchWindow, windows + 1);
        await cluster.AdvanceAsync(PooledLeaseLimits.LossBatchWindow);

        await instance.Probe.WaitForAsync("lost", "the plugin to be told that its lease is lost");
        var acknowledged = await backend.LeaseLogger.WaitForAsync($"The pool acknowledged that a connection lease of the plugin instance {instance.InstanceId:N} is lost.", LeaseCluster.Guard);
        acknowledged.Should().NotBeNull("the backend logs that the pool acknowledged the loss");
        instance.Probe.Lines().Should().NotContain("released", "the plugin holds the lease until the gate opens");
        cluster.Slots.ValidRows(instance.LeaseKey).Should().Be(1, "only the pool's release frees the slot");
        backend.PooledLeases.HeldBy(backend.BindingOf(instance, replica)).Should().Be(1);
        cluster.Observed.Events.Should().NotContain(slot => slot.Kind == "release" && slot.Key == instance.LeaseKey);

        await File.WriteAllTextAsync(gate, "open");

        await instance.Probe.WaitForAsync("released", "the plugin to release the lease it was told is lost");
        instance.Probe.Lines().Should().StartWith(["acquired", "lost", "released"]);
        await cluster.Observed.WhenReleasedAsync(instance.LeaseKey);
        cluster.Slots.ValidRows(instance.LeaseKey).Should().Be(0);
        backend.PooledLeases.HeldBy(backend.BindingOf(instance, replica)).Should().Be(0);
    }

    [Fact]
    public async Task Killing_the_pool_process_frees_the_slot_only_after_the_time_to_live_has_passed_and_the_process_has_exited()
    {
        await using var cluster = new LeaseCluster();
        var backend = await cluster.AddReplicaAsync("backend-a");
        var instance = await backend.StartInstanceAsync(Guid.NewGuid(), backend.NewProbe());
        await instance.Probe.WaitForAsync("acquired", "the plugin to acquire its connection lease");
        var replica = await backend.ReplicaAsync();

        await backend.Container.LosePoolAsync();

        await cluster.PassAsync(LeaseCluster.TimeToLive - TimeSpan.FromMilliseconds(1));
        cluster.Observed.Events.Should().NotContain(slot => slot.Kind == "release" && slot.Key == instance.LeaseKey, "no check listed the lease for less than the time to live");
        cluster.Slots.ValidRows(instance.LeaseKey).Should().Be(1);

        await cluster.PassAsync(TimeSpan.FromMilliseconds(1));
        await cluster.Observed.WhenReleasedAsync(instance.LeaseKey, backend, "the slot to be released at the time to live after the pool was lost");
        var unlisted = await backend.LeaseLogger.WaitForAsync(UnlistedRelease(instance, backend), LeaseCluster.Guard);
        unlisted.Should().NotBeNull("the backend logs that no check listed the lease for the time to live");
        unlisted!.Value.Level.Should().Be(LogLevel.Warning);
        var release = cluster.Observed.Events.Single(slot => slot.Kind == "release" && slot.Key == instance.LeaseKey);
        release.ExitedProcessIds.Should().Contain(replica.ProcessId, "the pool process had exited when the slot was released");
        cluster.Slots.ValidRows(instance.LeaseKey).Should().Be(0);
    }

    [Fact]
    public async Task A_pool_that_stops_reading_is_abandoned_when_its_lease_is_lost()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the pool process is stopped with SIGSTOP");
        await using var cluster = new LeaseCluster();
        var backend = await cluster.AddReplicaAsync("backend-a", transport: PoolTransport.Pipes);
        var instance = await backend.StartInstanceAsync(Guid.NewGuid(), backend.NewProbe());
        await instance.Probe.WaitForAsync("acquired", "the plugin to acquire its connection lease");
        var stopped = await backend.ReplicaAsync();
        var lossDeadlines = cluster.Time.CreatedCount(TimeSpan.FromSeconds(2));
        var restartDelays = cluster.Time.CreatedCount(LeaseReplica.RestartDelay);
        var process = backend.Launcher.Launched.Single(launched => launched.ProcessId == stopped.ProcessId);
        Stop(stopped.ProcessId);
        try
        {
            var windows = cluster.Time.CreatedCount(PooledLeaseLimits.LossBatchWindow);
            backend.Phase.Set(ReplicaPhase.Fencing);
            await cluster.Time.WaitForTimerAsync(PooledLeaseLimits.LossBatchWindow, windows + 1);
            await cluster.AdvanceAsync(PooledLeaseLimits.LossBatchWindow);
            await cluster.Time.WaitForTimerAsync(TimeSpan.FromSeconds(2), lossDeadlines + 1);
            cluster.Slots.ValidRows(instance.LeaseKey).Should().Be(1, "the lease is not released while the pool may still act on it");
            backend.Directory.Find(stopped.ReplicaId).Should().NotBeNull("the pool is still published until its deadline passes");
            cluster.Observed.Events.Should().NotContain(slot => slot.Kind == "release" && slot.Key == instance.LeaseKey);

            await cluster.AdvanceAsync(TimeSpan.FromMilliseconds(1999));
            backend.Directory.Find(stopped.ReplicaId).Should().NotBeNull("the pool is given its whole 2 s");
            cluster.Observed.Events.Should().NotContain(slot => slot.Kind == "release" && slot.Key == instance.LeaseKey);

            await cluster.AdvanceAsync(TimeSpan.FromMilliseconds(1));
            await backend.WhenLoggedAsync(LogLevel.Error, "is abandoned: it did not acknowledge a lost connection lease", "the backend to abandon the pool after its 2 s deadline passed without an acknowledgement");
            await cluster.Observed.WhenReleasedAsync(instance.LeaseKey, backend, "the slot to be released after the backend abandoned the pool and the pool process had to exit");

            var release = cluster.Observed.Events.Single(slot => slot.Kind == "release" && slot.Key == instance.LeaseKey);
            release.ExitedProcessIds.Should().Contain(stopped.ProcessId);
            backend.Directory.Find(stopped.ReplicaId).Should().BeNull();
            backend.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Error && entry.Message.Contains("is abandoned: it did not acknowledge a lost connection lease"));

            await cluster.Time.WaitForTimerAsync(LeaseReplica.RestartDelay, restartDelays + 1);
            await cluster.AdvanceAsync(LeaseReplica.RestartDelay);
            var next = await backend.ReplicaAsync();
            next.ReplicaId.Should().NotBe(stopped.ReplicaId);
            next.ProcessId.Should().NotBe(stopped.ProcessId);
        }
        finally
        {
            KillIfRunning(process);
        }
    }

    [Fact]
    public async Task A_connecting_pool_that_stops_reading_is_abandoned_and_its_lease_is_released_at_the_time_to_live_while_the_process_still_exists()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the pool process is stopped with SIGSTOP");
        await using var cluster = new LeaseCluster();
        var backend = await cluster.AddReplicaAsync("backend-a");
        var instance = await backend.StartInstanceAsync(Guid.NewGuid(), backend.NewProbe());
        await instance.Probe.WaitForAsync("acquired", "the plugin to acquire its connection lease");
        var stopped = await backend.ReplicaAsync();
        var process = backend.Container.ConnectedProcesses.Single(connected => connected.ProcessId == stopped.ProcessId);
        var lossDeadlines = cluster.Time.CreatedCount(PooledLeaseLimits.LossDeliveryDeadline);
        var graceTimers = cluster.Time.CreatedCount(backend.Container.ExternalSessions.Grace);
        var stoppedAt = cluster.Time.GetUtcNow();
        Stop(stopped.ProcessId);
        try
        {
            var windows = cluster.Time.CreatedCount(PooledLeaseLimits.LossBatchWindow);
            backend.Phase.Set(ReplicaPhase.Fencing);
            await cluster.Time.WaitForTimerAsync(PooledLeaseLimits.LossBatchWindow, windows + 1);
            await cluster.AdvanceAsync(PooledLeaseLimits.LossBatchWindow);
            await cluster.Time.WaitForTimerAsync(PooledLeaseLimits.LossDeliveryDeadline, lossDeadlines + 1);
            cluster.Slots.ValidRows(instance.LeaseKey).Should().Be(1, "the lease is not released while the pool may still act on it");
            backend.Directory.Find(stopped.ReplicaId).Should().NotBeNull("the pool is still published until its deadline passes");

            await cluster.AdvanceAsync(PooledLeaseLimits.LossDeliveryDeadline - TimeSpan.FromMilliseconds(1));
            backend.Directory.Find(stopped.ReplicaId).Should().NotBeNull("the pool is given its whole 2 s");
            await cluster.AdvanceAsync(TimeSpan.FromMilliseconds(1));
            await backend.WhenLoggedAsync(LogLevel.Error, "is abandoned: it did not acknowledge a lost connection lease", "the backend to abandon the pool after its 2 s deadline passed without an acknowledgement");
            await cluster.Time.WaitForTimerAsync(backend.Container.ExternalSessions.Grace, graceTimers + 1);
            backend.Directory.Find(stopped.ReplicaId).Should().BeNull("the abandoned replica is unpublished at once");
            cluster.Observed.Events.Should().NotContain(slot => slot.Kind == "release" && slot.Key == instance.LeaseKey, "the lease is released at the time to live, not at the abandonment");

            await cluster.PassAsync(LeaseCluster.TimeToLive - (cluster.Time.GetUtcNow() - stoppedAt) - TimeSpan.FromMilliseconds(1));
            cluster.Observed.Events.Should().NotContain(slot => slot.Kind == "release" && slot.Key == instance.LeaseKey, "the time to live since the last check has not passed");
            await cluster.PassAsync(TimeSpan.FromMilliseconds(1));
            await cluster.Observed.WhenReleasedAsync(instance.LeaseKey, backend, "the slot to be released at the time to live after the backend abandoned the pool");

            var release = cluster.Observed.Events.Single(slot => slot.Kind == "release" && slot.Key == instance.LeaseKey);
            release.ExitedProcessIds.Should().NotContain(stopped.ProcessId, "the backend sees no exit of a pool that connects; the stopped process still exists");
            process.ExitObserved.Should().BeFalse();
            backend.Directory.TryGetLocal(PoolIds.Default).Should().BeNull("nobody starts a new process, so no default replica is published after the abandonment");
            cluster.Slots.ValidRows(instance.LeaseKey).Should().Be(0);
        }
        finally
        {
            await process.DisposeAsync();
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

        await holder.Container.LosePoolAsync();

        await cluster.PassAsync(LeaseCluster.TimeToLive - TimeSpan.FromMilliseconds(1));
        cluster.Observed.Events.Should().NotContain(slot => slot.Kind == "release" && slot.Key == held.LeaseKey, "the slot is held until no check listed the lease for the time to live");
        await cluster.PassAsync(TimeSpan.FromMilliseconds(1));
        await cluster.Observed.WhenReleasedAsync(held.LeaseKey);
        waiting.AllowRetry();
        await cluster.Observed.WhenAttemptedAsync(held.LeaseKey, 3);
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
        await cluster.Observed.WhenReleasedAsync(first.LeaseKey);

        await backend.StartInstanceAsync(instanceId, probe);

        await probe.WaitForAsync("acquired", "the restarted run to acquire its connection lease", 2);
        cluster.Slots.ValidRows(first.LeaseKey).Should().Be(1);
    }

    private static string UnlistedRelease(LeaseInstance instance, LeaseReplica backend) =>
        $"of the plugin instance {instance.InstanceId:N} was released because no check from its pool listed it for {backend.MutexOptions.TimeToLive}.";

    private static void Stop(int processId)
    {
        using var stop = Process.Start(new ProcessStartInfo("kill", $"-STOP {processId}") { UseShellExecute = false })!;
        if (!stop.WaitForExit(LeaseCluster.Guard))
        {
            stop.Kill();
            throw new TimeoutException($"kill -STOP {processId} did not return within {LeaseCluster.Guard.TotalSeconds:0} s.");
        }

        if (stop.ExitCode != 0)
        {
            throw new InvalidOperationException($"kill -STOP {processId} exited with {stop.ExitCode}.");
        }
    }

    private static void KillIfRunning(IPoolProcess process)
    {
        try
        {
            if (!process.Exited.IsCompleted)
            {
                process.Kill();
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }
}
