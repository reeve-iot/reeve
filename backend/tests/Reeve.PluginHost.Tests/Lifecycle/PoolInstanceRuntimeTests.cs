using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Lifecycle;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Tests.Lifecycle;

public sealed class PoolInstanceRuntimeTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static CreateInstanceRequest Prepared(PoolRig rig, CreateInstanceRequest request) =>
        request with { Grant = rig.Files.Prepared(request.Grant) };

    [Fact]
    public async Task An_instance_is_created_started_drained_restored_and_disposed_through_the_pool_host()
    {
        await using var rig = await PoolRig.StartAsync();
        var runtime = new PoolInstanceRuntime(rig.Host);
        var probe = rig.NewProbe();
        var instanceId = Guid.NewGuid();
        var spec = Prepared(rig, rig.CreateRequest(instanceId, probe, ("drain", "state"), ("health", "Degraded")));

        var capabilities = await runtime.CreateAsync(spec, CancellationToken.None).WaitAsync(HangGuard);
        var health = await runtime.StartAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard);
        var captured = await runtime.CaptureDrainAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard);
        await runtime.RestoreDrainAsync(instanceId, [0, 255, 7], CancellationToken.None).WaitAsync(HangGuard);
        await runtime.DisposeAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard);

        capabilities.Contracts.Should().Contain(InstanceContracts.Drain);
        health.Status.Should().Be(PluginHealthStatus.Degraded);
        captured.Should().Equal(1, 2, 3);
        probe.Lines().Should().Contain("drain-restore:3:00FF07");
        rig.Host.InstanceIds.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_without_the_drain_contract_captures_nothing_and_a_created_slot_can_be_created_again_after_its_disposal()
    {
        await using var rig = await PoolRig.StartAsync();
        var runtime = new PoolInstanceRuntime(rig.Host);
        var instanceId = Guid.NewGuid();
        await runtime.CreateAsync(Prepared(rig, rig.BareCreateRequest(instanceId)), CancellationToken.None).WaitAsync(HangGuard);
        await runtime.StartAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard);

        var captured = await runtime.CaptureDrainAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard);
        await runtime.DisposeAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard);
        var again = await runtime.CreateAsync(Prepared(rig, rig.BareCreateRequest(instanceId)), CancellationToken.None).WaitAsync(HangGuard);

        captured.Should().BeNull();
        again.Contracts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_dispose_of_an_instance_the_host_does_not_hold_is_a_no_op()
    {
        await using var rig = await PoolRig.StartAsync();
        var runtime = new PoolInstanceRuntime(rig.Host);

        var dispose = () => runtime.DisposeAsync(Guid.NewGuid(), CancellationToken.None);

        await dispose.Should().NotThrowAsync();
    }
}
