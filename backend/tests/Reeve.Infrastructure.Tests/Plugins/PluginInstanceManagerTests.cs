using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstanceManagerTests
{
    private const string Reference = "ref:vault:home/db#password";

    private readonly IPluginInstanceRowStore rows = Substitute.For<IPluginInstanceRowStore>();
    private readonly PluginInstanceManager manager;
    private readonly Guid instanceId = Guid.NewGuid();

    public PluginInstanceManagerTests()
    {
        rows.LoadForStartAsync(instanceId, Arg.Any<PluginConfig?>(), Arg.Any<CancellationToken>())
            .Returns(new PluginInstanceRow("matter", true, 1));
        manager = TestPluginInstanceManagers.Build(rows: rows);
    }

    private IPluginFaultSnapshot Snapshot => manager;

    [Fact]
    public void GetHealth_returns_faulted_with_message_when_instance_failed_to_start()
    {
        manager.FaultedPlugins[instanceId] = new StandingFault("test-plugin", "Connection refused");

        var health = manager.GetHealth(instanceId);

        health.Status.Should().Be(PluginHealthStatus.Faulted);
        health.Message.Should().Be("Connection refused");
    }

    [Fact]
    public void GetHealth_returns_unknown_for_instance_that_was_never_started()
    {
        manager.GetHealth(instanceId).Status.Should().Be(PluginHealthStatus.Unknown);
    }

    [Fact]
    public void Fault_snapshot_lists_a_faulted_instance_and_a_secret_wait_apart_so_one_cause_is_one_entry()
    {
        var waiting = Guid.NewGuid();
        manager.FaultedPlugins[instanceId] = new StandingFault("matter", "no module");
        manager.FaultedPlugins[waiting] = new StandingFault("esphome", "Waiting for secret reference 'ref:x': NotFound.");
        manager.SecretWaits.RecordFailure(waiting, "ref:x", SecretProviderFailureKind.NotFound);

        Snapshot.Faulted().Should().ContainSingle().Which.Should().BeEquivalentTo(new { InstanceId = instanceId, PluginTypeId = "matter", Message = "no module" });
        Snapshot.WaitingForSecret().Should().ContainSingle().Which.InstanceId.Should().Be(waiting);
    }

    [Fact]
    public async Task Fault_snapshot_keeps_a_standing_refusal_while_the_next_start_reads_and_drops_it_when_that_start_ends_without_one()
    {
        await manager.StartInstanceWithResultAsync(instanceId, CancellationToken.None);
        var load = new TaskCompletionSource<PluginInstanceRow?>();
        rows.LoadForStartAsync(instanceId, Arg.Any<PluginConfig?>(), Arg.Any<CancellationToken>()).Returns(load.Task);

        var restart = manager.RestartInstanceAsync(instanceId, CancellationToken.None);

        Snapshot.Faulted().Should().ContainSingle().Which.InstanceId.Should().Be(instanceId);

        load.SetResult(null);
        await restart;

        Snapshot.Faulted().Should().BeEmpty();
    }

    [Fact]
    public async Task The_health_of_an_instance_a_pool_supervisor_drives_carries_the_state_the_supervisor_holds()
    {
        var backingOff = Guid.NewGuid();
        var starting = Guid.NewGuid();
        var refused = Guid.NewGuid();
        manager.FaultedPlugins[backingOff] = new StandingFault("pooled.plugin", "The start failed.");
        manager.SupervisorStates[backingOff] = SupervisorState.BackingOff;
        manager.SupervisorStates[starting] = SupervisorState.Starting;
        manager.FaultedPlugins[refused] = new StandingFault("native.plugin", "The start failed.");

        var listed = await Snapshot.HealthAsync(CancellationToken.None);

        listed.ToDictionary(status => status.InstanceId, status => status.SupervisorState).Should().Equal(new Dictionary<Guid, string?>
        {
            [backingOff] = "BackingOff",
            [starting] = "Starting",
            [refused] = null,
        });
    }

    [Fact]
    public async Task The_health_of_named_instances_is_what_their_pools_observed_and_an_unknown_one_is_left_out()
    {
        var pooled = Substitute.For<IPooledInstances>();
        pooled.Running().Returns([(instanceId, "ok-plugin", "pool-a")]);
        pooled.HealthOf(instanceId).Returns(new PluginHealthReport(PluginHealthStatus.Healthy, "Ready.", DateTimeOffset.UnixEpoch));
        IPluginFaultSnapshot snapshot = TestPluginInstanceManagers.Build(pooled: pooled);

        var listed = await snapshot.HealthOfAsync([instanceId, Guid.NewGuid()], CancellationToken.None);

        listed.Should().Equal(new Reeve.Application.ReplicaStatus.PluginInstanceHealthStatus(instanceId, "Healthy", "Ready."));
    }

    [Fact]
    public void An_instance_that_waits_for_a_secret_reads_degraded_and_names_the_reference_until_it_resolves()
    {
        manager.SecretWaits.RecordFailure(instanceId, Reference, SecretProviderFailureKind.NotFound);

        var waiting = manager.GetHealth(instanceId);
        manager.SecretWaits.Clear(instanceId);

        waiting.Status.Should().Be(PluginHealthStatus.Degraded);
        waiting.Message.Should().Be($"Waiting for secret reference '{Reference}': NotFound.");
        manager.GetHealth(instanceId).Status.Should().Be(PluginHealthStatus.Unknown);
    }

    [Fact]
    public void A_repeated_secret_failure_is_a_change_only_when_its_reason_changes()
    {
        var waits = new SecretReferenceWaitTracker();

        waits.RecordFailure(instanceId, Reference, SecretProviderFailureKind.NotFound).ReasonChanged.Should().BeTrue();
        waits.RecordFailure(instanceId, Reference, SecretProviderFailureKind.NotFound).ReasonChanged.Should().BeFalse();
        waits.RecordFailure(instanceId, "ref:vault:home/other#password", SecretProviderFailureKind.NotFound).ReasonChanged.Should().BeTrue();
    }

    [Fact]
    public void BuiltInInstancelessPluginTypeIds_includes_the_seeded_system_type()
    {
        PluginRegistry.BuiltInInstancelessPluginTypeIds.Should().Contain(SeedIds.SystemPluginTypeId,
            "the permanently seeded 'system' attribution instance has no runnable plugin factory");
    }
}
