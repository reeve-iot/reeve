using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;
using Reeve.Tests.Shared;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginDiagnosticsHealthTests : IDisposable
{
    private readonly Guid instanceId;
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly IPluginInstanceManager manager = Substitute.For<IPluginInstanceManager>();
    private readonly IPluginHealthView healthView = Substitute.For<IPluginHealthView>();
    private readonly RemotePluginRig rig = new();
    private readonly FixedPoolHostRule hostRule = FixedPoolHostRule.Never().HostedElsewhere(PoolForwardRig.PoolId).Placing(RemotePluginRig.TypeId, PoolForwardRig.PoolId);

    public PluginDiagnosticsHealthTests()
    {
        instanceId = rig.Forward.InstanceId;
        db.PluginInstances.Add(new PluginInstance(instanceId, RemotePluginRig.TypeId, "Test", true, DateTimeOffset.UtcNow));
        db.SaveChanges();
        manager.GetHealthSnapshot(instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Unknown, "Instance is not running.", null, 0, null, null, null));
    }

    public void Dispose() => db.Dispose();

    private void Composed(PluginHealthStatus status, string message) =>
        healthView.ReadAsync(Arg.Any<IReadOnlyCollection<PluginInstance>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, ComposedPluginHealth> { [instanceId] = new(status, message, "reeve-host") });

    private Task<PluginDiagnosticsPayload> BuildAsync(bool pooledType = true) =>
        new PluginDiagnosticsService(
            db,
            pooledType ? rig.Registry : new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])),
            manager,
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
                db, DataProtectionProvider.Create(nameof(PluginDiagnosticsHealthTests)), NullLogger<Reeve.Infrastructure.Integrations.IntegrationSettingsStore>.Instance),
            Substitute.For<IAuthorizationService>(),
            Options.Create(new PluginsOptions()),
            Substitute.For<IReplicaIdentity>(),
            NullLogger<PluginDiagnosticsService>.Instance,
            healthView,
            poolHostRule: pooledType ? hostRule : FixedPoolHostRule.Never().HostedElsewhere(PoolForwardRig.PoolId)).BuildAsync(Guid.NewGuid(), instanceId, CancellationToken.None);

    [Fact]
    public async Task An_instance_the_host_has_faulted_shows_the_fault_and_its_reason_when_no_remote_object_exists()
    {
        Composed(PluginHealthStatus.Faulted, "The adapter could not start.");

        var payload = await BuildAsync();

        (payload.CurrentHealth, payload.FaultedReason, payload.HealthReplicaId).Should().Be(("Faulted", "The adapter could not start.", "reeve-host"));
    }

    [Fact]
    public async Task An_instance_that_runs_here_keeps_the_health_of_this_replica_and_the_view_is_not_read()
    {
        manager.IsInstanceRunning(instanceId).Returns(true);
        manager.GetHealthSnapshot(instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, "Ready.", null, 2, null, null, null));
        Composed(PluginHealthStatus.Faulted, "ignored");

        var payload = await BuildAsync();

        (payload.CurrentHealth, payload.RestartCount).Should().Be(("Healthy", 2));
        await healthView.DidNotReceiveWithAnyArgs().ReadAsync(default!, default);
    }

    [Fact]
    public async Task An_instance_not_running_here_whose_composed_health_is_not_known_keeps_the_local_snapshot()
    {
        var payload = await BuildAsync();

        payload.CurrentHealth.Should().Be("Unknown");
    }

    [Fact]
    public async Task A_local_instance_that_stopped_keeps_its_restart_count_while_the_composed_health_supplies_the_state()
    {
        manager.GetHealthSnapshot(instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Faulted, "stopped", null, 4, "stopped", null, null));
        Composed(PluginHealthStatus.Faulted, "The adapter could not start.");

        var payload = await BuildAsync();

        (payload.RestartCount, payload.FaultedReason).Should().Be((4, "The adapter could not start."));
    }

    [Fact]
    public async Task An_instance_that_starts_here_in_a_pool_this_replica_hosts_keeps_the_health_of_this_replica_and_the_view_is_not_read()
    {
        hostRule.HostedHere(PoolForwardRig.PoolId);
        Composed(PluginHealthStatus.Healthy, "Healthy at the other replica.");

        var payload = await BuildAsync();

        (payload.CurrentHealth, payload.HealthReplicaId).Should().Be(("Unknown", null));
        await healthView.DidNotReceiveWithAnyArgs().ReadAsync(default!, default);
    }

    [Fact]
    public async Task An_instance_of_a_type_that_is_not_pooled_keeps_the_health_of_this_replica()
    {
        Composed(PluginHealthStatus.Faulted, "ignored");

        var payload = await BuildAsync(pooledType: false);

        (payload.CurrentHealth, payload.HealthReplicaId).Should().Be(("Unknown", null));
        await healthView.DidNotReceiveWithAnyArgs().ReadAsync(default!, default);
    }
}
