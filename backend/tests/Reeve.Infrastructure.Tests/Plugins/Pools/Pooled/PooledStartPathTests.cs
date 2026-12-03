using System.Runtime.Loader;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledStartPathTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private PooledRig rig = null!;
    private PoolHostFakes host = null!;
    private PluginInstanceManager? manager;

    public async ValueTask InitializeAsync()
    {
        rig = await PooledRig.StartAsync();
        host = PoolHostFakes.Create();
        HostServicesAre(host.Host);
    }

    public async ValueTask DisposeAsync()
    {
        if (manager is not null)
        {
            await manager.StopAllAsync(CancellationToken.None);
        }

        await rig.DisposeAsync();
    }

    [Fact]
    public async Task An_instance_of_a_listed_type_starts_in_the_pool()
    {
        InstallPoolFixture();
        SetConfig();
        manager = ManagerListing(FixtureTypeId);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);

        RequireOk(result);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        manager.GetInputPlugin(_instanceId).Should().NotBeNull();
        rig.Instances.BoundTo(rig.ReplicaId).Should().Equal(_instanceId);
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        PluginContextsOf(_instanceId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_while_the_pool_is_not_running_fails_with_pool_not_running_and_does_not_say_the_type_cannot_run_in_the_pool()
    {
        InstallPoolFixture();
        SetConfig();
        var types = new PooledPluginTypes(
            Substitute.For<IPluginTypeDescriptorStore>(), rig.Replicas, new PoolCalls(() => rig.Replicas), rig.Instances, rig.Time,
            Options.Create(new PluginPoolsOptions { Default = { Types = [FixtureTypeId] } }),
            PooledEgressParts.WithoutGates);
        manager = NewManager(pooledTypes: types);
        await rig.LoseReplica();

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);

        var reason = result.Should().BeOfType<CallResult.Failed>().Which.Reason;
        reason.Should().Contain(PluginCallCodes.PoolNotRunning).And.NotContain("cannot run in the pool");
    }

    [Fact]
    public async Task A_pooled_instance_is_logged_as_started_in_the_default_pool_and_not_in_an_isolated_context()
    {
        InstallPoolFixture();
        SetConfig();
        var logger = new RecordingLogger<PluginInstanceManager>();
        manager = ManagerListing(FixtureTypeId, logger);

        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));

        logger.Entries.Select(entry => entry.Message).Should().Contain(message => message.Contains("started in the default pool", StringComparison.Ordinal))
            .And.NotContain(message => message.Contains("isolated ALC context", StringComparison.Ordinal) && message.Contains("started", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_instance_of_an_unlisted_type_starts_in_process()
    {
        InstallInProcessFixture();
        manager = ManagerListing(FixtureTypeId);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);

        RequireOk(result);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        rig.Instances.BoundTo(rig.ReplicaId).Should().BeEmpty();
        PluginContextsOf(_instanceId, TypeId).Should().ContainSingle();
    }

    [Fact]
    public void A_listed_type_without_an_assembly_path_is_not_started_in_the_pool()
    {
        manager = ManagerListing(FixtureTypeId);

        manager.RunsInPool(FixtureTypeId, string.Empty).Should().BeFalse();
        manager.RunsInPool(FixtureTypeId, "native.dll").Should().BeTrue();
        manager.RunsInPool("unlisted", "native.dll").Should().BeFalse();
    }

    [Fact]
    public async Task The_listed_type_is_matched_ignoring_case()
    {
        InstallPoolFixture();
        SetConfig();
        manager = ManagerListing("POOL-Fixture");

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);

        RequireOk(result);
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        PluginContextsOf(_instanceId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_resolve_failure_fails_the_start_and_names_the_cause()
    {
        InstallPoolFixture();
        SetConfig();
        var types = Substitute.For<IPooledPluginTypes>();
        types.RunsInPool(FixtureTypeId).Returns(true);
        types.ResolveAsync(FixtureTypeId, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<IPluginFactory>(_ => throw new PooledPluginCallException(PluginCallCodes.AssemblyNotLoadable, "The assembly cannot be loaded."));
        manager = NewManager(pooledTypes: types);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);

        result.Should().BeOfType<CallResult.Failed>().Which.Reason.Should().Contain(PluginCallCodes.AssemblyNotLoadable);
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Contain(PluginCallCodes.AssemblyNotLoadable);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        PluginContextsOf(_instanceId).Should().BeEmpty();
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
    }

    [Fact]
    public async Task A_start_that_overruns_fails_at_the_lifecycle_budget_and_the_instance_starts_again()
    {
        InstallPoolFixture();
        var probe = rig.NewProbe();
        var clock = new TimerCountingTimeProvider();
        ManagerTimeProvider = clock;
        var logger = new RecordingLogger<PluginInstanceManager>();
        SetConfig(("start", "wait"), ("probe", probe.Path));
        manager = ManagerListing(FixtureTypeId, logger);

        var start = manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);
        await rig.Calls.WaitForCallAsync(LifecycleTargets.Start);
        await AdvanceUntilCompletedAsync(clock, start);

        (await start.WaitAsync(HangGuard)).Should().BeOfType<CallResult.Failed>();
        await probe.WaitForLineAsync("disposed");
        await rig.Host.WhenCopyEnded(_instanceId);
        rig.Calls.CountOf(LifecycleTargets.Dispose).Should().Be(1);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        await Spin.UntilAsync(() => logger.Entries.Any(entry => entry.Message.Contains("The abandoned StartAsync", StringComparison.Ordinal)), HangGuard);
        await manager.AbandonedCallsSettled(_instanceId).WaitAsync(HangGuard);

        SetConfig(("start", "ok"), ("probe", probe.Path));
        var again = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);

        RequireOk(again);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        rig.Instances.BoundTo(rig.ReplicaId).Should().Equal(_instanceId);
    }

    [Fact]
    public async Task A_host_call_never_runs_against_disposed_host_services_after_a_start_that_timed_out()
    {
        InstallPoolFixture();
        var probe = rig.NewProbe();
        var releaseDispose = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-dispose");
        var clock = new TimerCountingTimeProvider();
        ManagerTimeProvider = clock;
        var disposable = PoolHostFakes.Create(disposable: true);
        var hostDisposed = 0;
        var servedAfterDispose = 0;
        ((IAsyncDisposable)disposable.Host).When(services => services.DisposeAsync()).Do(_ => Interlocked.Exchange(ref hostDisposed, 1));
        disposable.Events.WhenForAnyArgs(events => events.DeviceStateChangedAsync(default!, default!, default))
            .Do(_ =>
            {
                if (Volatile.Read(ref hostDisposed) == 1)
                {
                    Interlocked.Increment(ref servedAfterDispose);
                }
            });
        HostServicesAre(disposable.Host);
        SetConfig(("start", "wait"), ("probe", probe.Path), ("dispose", "wait:" + releaseDispose), ("dispose-emit", "event"));
        manager = ManagerListing(FixtureTypeId);
        try
        {
            var start = manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);
            await rig.Calls.WaitForCallAsync(LifecycleTargets.Start);
            await AdvanceUntilCompletedAsync(clock, start);
            (await start.WaitAsync(HangGuard)).Should().BeOfType<CallResult.Failed>();
            await probe.WaitForLineAsync("disposing");
        }
        finally
        {
            await File.WriteAllTextAsync(releaseDispose, "released");
        }

        await rig.Host.WhenCopyEnded(_instanceId);
        await Spin.UntilAsync(
            () => Volatile.Read(ref hostDisposed) == 1,
            HangGuard,
            "the host services of the abandoned start were never disposed");
        rig.Calls.CountOf(LifecycleTargets.Dispose).Should().Be(1);
        servedAfterDispose.Should().Be(0);
        rig.Instances.BoundTo(rig.ReplicaId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_pooled_instance_that_exposes_peer_calls_is_listed_by_the_real_manager_and_answers_through_the_pool()
    {
        InstallPoolFixture();
        SetConfig(("peer", "echo"));
        manager = ManagerListing(FixtureTypeId);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));
        var callerId = Guid.NewGuid();
        var access = new PluginPeerInvokeAccess(callerId, manager, Substitute.For<IPluginAuditSink>());

        var listed = manager.GetPeerCallableInstances();
        var invocation = access.InvokeAsync(FixtureTypeId, "hello");
        string answer;
        try
        {
            answer = await invocation.WaitAsync(HangGuard);
        }
        catch (TimeoutException) when (!invocation.IsCompleted)
        {
            throw new TimeoutException($"The test waited {HangGuard.TotalSeconds:0} s for the pooled peer to answer the invoke.");
        }

        var peer = listed.Should().ContainSingle().Which;
        peer.InstanceId.Should().Be(_instanceId);
        peer.PluginTypeId.Should().Be(FixtureTypeId);
        peer.Handler.ExposesPeerCalls.Should().BeTrue();
        access.GetPeers().Should().ContainSingle().Which.InstanceId.Should().Be(_instanceId);
        answer.Should().Be($"unknown:{callerId:N}:hello");
    }

    [Fact]
    public async Task A_pooled_instance_that_hides_its_peer_handler_is_not_listed_and_cannot_be_invoked()
    {
        InstallPoolFixture();
        SetConfig(("peer", "hidden"));
        manager = ManagerListing(FixtureTypeId);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));
        var access = new PluginPeerInvokeAccess(Guid.NewGuid(), manager, Substitute.For<IPluginAuditSink>());

        manager.GetPeerCallableInstances().Should().BeEmpty();
        var invoke = async () =>
        {
            var invocation = access.InvokeAsync(FixtureTypeId, "hello");
            try
            {
                await invocation.WaitAsync(HangGuard);
            }
            catch (TimeoutException) when (!invocation.IsCompleted)
            {
                throw new TimeoutException($"The test waited {HangGuard.TotalSeconds:0} s for the hidden peer to refuse the invoke.");
            }
        };

        await invoke.Should().ThrowAsync<PeerPluginNotAvailableException>();
    }

    [Fact]
    public async Task Stopping_the_instance_disposes_it_in_the_pool()
    {
        InstallPoolFixture();
        var probe = rig.NewProbe();
        SetConfig(("probe", probe.Path));
        manager = ManagerListing(FixtureTypeId);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));

        var result = await manager.StopInstanceWithResultAsync(_instanceId, CancellationToken.None);

        result.Should().BeOfType<CallResult.Stopped>();
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        rig.Calls.CountOf(LifecycleTargets.Stop).Should().Be(1);
        rig.Calls.CountOf(LifecycleTargets.Dispose).Should().Be(1);
        probe.Lines().Should().ContainInOrder("stopped", "disposed");
        rig.Instances.BoundTo(rig.ReplicaId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_config_change_restarts_the_instance_in_the_pool_with_the_new_config()
    {
        InstallPoolFixture();
        var first = rig.NewProbe();
        var second = rig.NewProbe();
        SetConfig(("probe", first.Path));
        manager = ManagerListing(FixtureTypeId);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));
        await first.WaitForLineAsync("creating");

        SetConfig(("probe", second.Path));
        await manager.RestartInstanceAsync(_instanceId, CancellationToken.None);

        await second.WaitForLineAsync("creating");
        first.Lines().Should().ContainInOrder("creating", "stopped", "disposed");
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(2);
        rig.Instances.BoundTo(rig.ReplicaId).Should().Equal(_instanceId);
    }

    [Fact]
    public async Task Reloading_a_pooled_instance_restarts_it_in_the_pool()
    {
        InstallPoolFixture();
        var probe = rig.NewProbe();
        SetConfig(("probe", probe.Path));
        manager = ManagerListing(FixtureTypeId);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, CancellationToken.None);

        RequireOk(result);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(2);
        rig.Calls.CountOf(LifecycleTargets.Dispose).Should().Be(1);
        probe.Lines().Count(line => line == "creating").Should().Be(2);
        rig.Instances.BoundTo(rig.ReplicaId).Should().Equal(_instanceId);
        PluginContextsOf(_instanceId).Should().BeEmpty();
    }

    private PluginInstanceManager ManagerListing(string listed, Microsoft.Extensions.Logging.ILogger<PluginInstanceManager>? logger = null)
    {
        var types = new PooledPluginTypes(
            StoredFixtureDescriptor(), rig.Replicas, new PoolCalls(() => rig.Replicas), rig.Instances, rig.Time,
            Options.Create(new PluginPoolsOptions { Default = { Types = [listed] } }),
            PooledEgressParts.WithoutGates);
        return NewManager(logger: logger, pooledTypes: types);
    }

    private static List<PluginLoadContext> PluginContextsOf(Guid instanceId, string pluginTypeId = FixtureTypeId) =>
        AssemblyLoadContext.All.OfType<PluginLoadContext>().Where(context => context.Name == $"Plugin.{pluginTypeId}.{instanceId:N}").ToList();

    private static async Task AdvanceUntilCompletedAsync(TimerCountingTimeProvider clock, Task<CallResult> start)
    {
        using var guard = new CancellationTokenSource(HangGuard);
        while (!start.IsCompleted)
        {
            guard.Token.ThrowIfCancellationRequested();
            clock.Advance(PluginLifecycleCall.Budget);
            await Task.Yield();
        }
    }
}
