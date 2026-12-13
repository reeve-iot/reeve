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
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginDiagnosticsHealthTests : IDisposable
{
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly IPluginInstanceManager manager = Substitute.For<IPluginInstanceManager>();
    private readonly IPluginHealthView healthView = Substitute.For<IPluginHealthView>();

    public PluginDiagnosticsHealthTests()
    {
        db.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Test", true, DateTimeOffset.UtcNow));
        db.SaveChanges();
        manager.GetHealthSnapshot(instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Unknown, "Instance is not running.", null, 0, null, null, null));
    }

    public void Dispose() => db.Dispose();

    private void Composed(PluginHealthStatus status, string message) =>
        healthView.ReadAsync(Arg.Any<IReadOnlyCollection<PluginInstance>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, ComposedPluginHealth> { [instanceId] = new(status, message, "reeve-host") });

    private Task<PluginDiagnosticsPayload> BuildAsync() =>
        new PluginDiagnosticsService(
            db,
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])),
            manager,
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
                db, DataProtectionProvider.Create(nameof(PluginDiagnosticsHealthTests)), NullLogger<Reeve.Infrastructure.Integrations.IntegrationSettingsStore>.Instance),
            Substitute.For<IAuthorizationService>(),
            Options.Create(new PluginsOptions()),
            Substitute.For<IReplicaIdentity>(),
            NullLogger<PluginDiagnosticsService>.Instance,
            healthView).BuildAsync(Guid.NewGuid(), instanceId, CancellationToken.None);

    [Fact]
    public async Task An_instance_the_host_has_faulted_shows_the_fault_and_its_reason_when_no_remote_object_exists()
    {
        Composed(PluginHealthStatus.Faulted, "The adapter could not start.");

        var payload = await BuildAsync();

        (payload.CurrentHealth, payload.FaultedReason).Should().Be(("Faulted", "The adapter could not start."));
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
}
