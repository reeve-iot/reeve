using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Application.Configuration;
using Reeve.Application.ReplicaStatus;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class RecoveryControllerPluginToggleTests
{
    private static readonly Guid InstanceId = Guid.NewGuid();

    private static ReeveDbContext SeededDb(bool enabled)
    {
        var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.PluginInstances.Add(new PluginInstance(InstanceId, "acme", "Acme", enabled, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
        return db;
    }

    private static RecoveryController Controller(
        ReeveDbContext db, IDeploymentCapabilities capabilities, IPluginInstanceLifecycleWriter? writer = null) => new(
        Substitute.For<ISafeModeState>(),
        Substitute.For<IBootStateStore>(),
        Substitute.For<IReplicaBootStateStore>(),
        Substitute.For<IRecoveryReplicaIdentity>(),
        new RecoveryRestartCoordinator(
            Substitute.For<IRecoveryReplicaIdentity>(),
            Substitute.For<IReplicaIdentity>(),
            Substitute.For<IReplicaBootStateStore>(),
            Substitute.For<IRunningReplicas>(),
            Substitute.For<IReplicaRequestRelay>(),
            Substitute.For<IRecoveryHostTerminator>(),
            capabilities,
            NullLogger<RecoveryRestartCoordinator>.Instance),
        Substitute.For<IReplicaRosterReader>(),
        db,
        writer ?? Substitute.For<IPluginInstanceLifecycleWriter>(),
        Substitute.For<IAuditWriter>(),
        Options.Create(new BootstrapOptions()),
        capabilities,
        NullLogger<RecoveryController>.Instance);

    [Fact]
    public async Task Toggling_a_plugin_is_refused_and_changes_nothing_while_plugin_install_is_switched_off()
    {
        using var db = SeededDb(enabled: true);
        var controller = Controller(db, DeploymentCapabilities.Off(CapabilitySwitches.PluginInstall));

        var act = () => controller.TogglePluginAsync(InstanceId, CancellationToken.None);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("plugin-install");
        (await db.PluginInstances.AsNoTracking().SingleAsync()).IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task Toggling_a_Deleting_plugin_on_answers_409_when_the_writer_refuses_the_enable()
    {
        using var db = SeededDb(enabled: false);
        var writer = Substitute.For<IPluginInstanceLifecycleWriter>();
        writer.EnableAsync(InstanceId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new PluginInstanceDeletingException(InstanceId)));
        var controller = Controller(db, DeploymentCapabilities.All, writer);

        var result = await controller.TogglePluginAsync(InstanceId, CancellationToken.None);

        result.Result.Should().BeOfType<ConflictObjectResult>();
    }

    [Fact]
    public async Task Toggling_a_disabled_plugin_enables_it_through_the_lifecycle_writer()
    {
        using var db = SeededDb(enabled: false);
        var writer = Substitute.For<IPluginInstanceLifecycleWriter>();
        var controller = Controller(db, DeploymentCapabilities.All, writer);

        var result = await controller.TogglePluginAsync(InstanceId, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RecoveryPluginToggleResponse>()
            .Which.IsEnabled.Should().BeTrue();
        await writer.Received(1).EnableAsync(InstanceId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await writer.DidNotReceiveWithAnyArgs().DisableAsync(default, default, default);
    }

    [Fact]
    public async Task Toggling_an_enabled_plugin_disables_it_through_the_lifecycle_writer()
    {
        using var db = SeededDb(enabled: true);
        var writer = Substitute.For<IPluginInstanceLifecycleWriter>();
        var controller = Controller(db, DeploymentCapabilities.All, writer);

        var result = await controller.TogglePluginAsync(InstanceId, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RecoveryPluginToggleResponse>()
            .Which.IsEnabled.Should().BeFalse();
        await writer.Received(1).DisableAsync(InstanceId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await writer.DidNotReceiveWithAnyArgs().EnableAsync(default, default, default);
    }

    [Fact]
    public async Task Listing_the_plugins_is_not_refused_while_plugin_install_is_switched_off()
    {
        using var db = SeededDb(enabled: true);
        var controller = Controller(db, DeploymentCapabilities.Off(CapabilitySwitches.PluginInstall));

        var result = await controller.GetPluginsAsync(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
    }
}
