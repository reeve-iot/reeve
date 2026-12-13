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
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginDiagnosticsRemoteTests : IDisposable
{
    private readonly RemotePluginRig rig = new(InstanceContracts.Diagnostics);
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly IPluginInstanceManager manager = Substitute.For<IPluginInstanceManager>();
    private readonly IPluginHealthView health = Substitute.For<IPluginHealthView>();
    private readonly Reeve.Tests.Shared.FixedPoolHostRule hostRule = Reeve.Tests.Shared.FixedPoolHostRule.Never().HostedElsewhere(PoolForwardRig.PoolId).Placing(RemotePluginRig.TypeId, PoolForwardRig.PoolId);
    private readonly Guid instanceId;

    public PluginDiagnosticsRemoteTests()
    {
        instanceId = rig.Forward.InstanceId;
        db.PluginInstances.Add(new PluginInstance(instanceId, RemotePluginRig.TypeId, "Fixture", true, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
        manager.GetHealthSnapshot(instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Unknown, "Instance is not running.", null, 0, null, null, null));
    }

    public void Dispose() => db.Dispose();

    private PluginDiagnosticsService Service() => new(
        db,
        rig.Registry,
        manager,
        IntegrationSettingsStoreTestFactory.Create(db, DataProtectionProvider.Create(nameof(PluginDiagnosticsRemoteTests)), NullLogger<IntegrationSettingsStore>.Instance),
        Substitute.For<IAuthorizationService>(),
        Options.Create(new PluginsOptions()),
        Substitute.For<IReplicaIdentity>(),
        NullLogger<PluginDiagnosticsService>.Instance,
        healthView: health,
        poolHostRule: hostRule);

    private void RoutesHealth(PluginHealthStatus status, string? message) =>
        health.ReadAsync(Arg.Any<IReadOnlyCollection<PluginInstance>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyDictionary<Guid, ComposedPluginHealth>>(
                new Dictionary<Guid, ComposedPluginHealth> { [instanceId] = new(status, message, "reeve-1") }));

    [Fact]
    public async Task The_diagnostics_of_a_remote_instance_take_the_health_from_the_roster_and_leave_the_fields_only_a_local_run_has_empty()
    {
        manager.GetLoadedOrRemotePlugin(instanceId).Returns(rig.Plugin);
        RoutesHealth(PluginHealthStatus.Faulted, "The plugin faulted at the host.");
        rig.Forward.PoolAnswers("{\"values\":{\"queue\":3}}");

        var payload = await Service().BuildAsync(Guid.NewGuid(), instanceId, CancellationToken.None);

        payload.CurrentHealth.Should().Be(nameof(PluginHealthStatus.Faulted));
        payload.FaultedReason.Should().Be("The plugin faulted at the host.");
        payload.LastStartedAtUtc.Should().BeNull();
        payload.RestartCount.Should().Be(0);
        payload.AssemblyPath.Should().BeNull();
        payload.PluginCustomData.Should().ContainKey("queue").WhoseValue.Should().Be(3L);
    }

    [Fact]
    public async Task A_healthy_remote_instance_has_no_faulted_reason()
    {
        manager.GetLoadedOrRemotePlugin(instanceId).Returns(rig.Plugin);
        RoutesHealth(PluginHealthStatus.Healthy, "ok");
        rig.Forward.PoolAnswers("{\"values\":{}}");

        var payload = await Service().BuildAsync(Guid.NewGuid(), instanceId, CancellationToken.None);

        payload.CurrentHealth.Should().Be(nameof(PluginHealthStatus.Healthy));
        payload.FaultedReason.Should().BeNull();
    }

    [Fact]
    public async Task An_instance_with_a_local_copy_keeps_the_local_snapshot_and_never_asks_the_roster()
    {
        manager.GetLoadedOrRemotePlugin(instanceId).Returns(Substitute.For<IReevePlugin>());
        manager.IsInstanceRunning(instanceId).Returns(true);
        manager.GetHealthSnapshot(instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch, 2, null, "/x.dll", RemotePluginRig.TypeId));

        var payload = await Service().BuildAsync(Guid.NewGuid(), instanceId, CancellationToken.None);

        payload.RestartCount.Should().Be(2);
        payload.CurrentHealth.Should().Be(nameof(PluginHealthStatus.Healthy));
        await health.DidNotReceiveWithAnyArgs().ReadAsync(default!, default);
    }

    [Fact]
    public async Task An_instance_that_runs_nowhere_this_backend_knows_asks_the_roster_and_keeps_the_local_snapshot_when_it_has_no_answer()
    {
        manager.GetLoadedOrRemotePlugin(instanceId).Returns((IReevePlugin?)null);

        var payload = await Service().BuildAsync(Guid.NewGuid(), instanceId, CancellationToken.None);

        payload.CurrentHealth.Should().Be(nameof(PluginHealthStatus.Unknown));
        await health.ReceivedWithAnyArgs(1).ReadAsync(default!, default);
    }

    [Fact]
    public async Task A_forward_that_ran_nothing_shows_its_code_in_the_collect_error()
    {
        var refusing = rig.Factory.CreateRemote(rig.Entry, new RefusingForward("not-host"), rig.Forgotten.Add, RemotePluginRig.Interval, rig.Sessions);
        manager.GetLoadedOrRemotePlugin(instanceId).Returns(refusing);
        RoutesHealth(PluginHealthStatus.Healthy, "ok");

        var payload = await Service().BuildAsync(Guid.NewGuid(), instanceId, CancellationToken.None);

        payload.PluginCustomData.Should().ContainKey("_error").WhoseValue.Should().Be("not-host");
    }

    private sealed class RefusingForward(string code) : Reeve.Infrastructure.Plugins.Cluster.PoolForward.IPoolForward
    {
        public Task<System.Text.Json.JsonElement> ForwardAsync(
            Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolForwardDestination destination,
            string target,
            System.Text.Json.JsonElement body,
            TimeSpan deadline,
            CancellationToken cancellationToken) =>
            Task.FromException<System.Text.Json.JsonElement>(new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginCallException(code, "nothing ran"));
    }
}
