using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations;

public sealed class IntegrationServiceTestNotificationRefusalTests : IDisposable
{
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly IPluginInstanceManager instances = Substitute.For<IPluginInstanceManager>();
    private readonly FixedPoolHostRefusals refusals = FixedPoolHostRefusals.Never();
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task A_test_notification_on_a_replica_that_does_not_host_the_pool_of_the_instance_is_refused_with_the_name_of_the_host()
    {
        await SeedInstanceNotRunningAsync();
        refusals.RefusingEveryInstance("The plugin instance runs in the pool 'garage', hosted by replica 'reeve-1'. This replica cannot reach it (not_pool_host).");

        var thrown = await FluentActions
            .Awaiting(() => CreateService().TestNotificationAsync(Guid.NewGuid(), instanceId, Request(), CancellationToken.None))
            .Should().ThrowAsync<PluginInstanceNotPoolHostException>();

        thrown.Which.Message.Should().Contain("hosted by replica 'reeve-1'");
    }

    [Fact]
    public async Task A_test_notification_for_an_instance_that_is_not_loaded_and_runs_in_no_foreign_pool_keeps_its_plain_refusal()
    {
        await SeedInstanceNotRunningAsync();

        var thrown = await FluentActions
            .Awaiting(() => CreateService().TestNotificationAsync(Guid.NewGuid(), instanceId, Request(), CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();

        thrown.Which.Should().NotBeOfType<PluginInstanceNotPoolHostException>();
        thrown.Which.Message.Should().Be($"Plugin instance '{instanceId}' is not loaded or available.");
    }

    private static TestNotificationRequest Request() => new("Title", "Message", "info");

    private async Task SeedInstanceNotRunningAsync()
    {
        db.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Notifier", true, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        instances.GetOutputPlugin(instanceId).Returns((Reeve.PluginAbstractions.IOutputPlugin?)null);
    }

    private IntegrationService CreateService() =>
        new(
            db,
            IntegrationSettingsStoreTestFactory.Create(
                db, DataProtectionProvider.Create(nameof(IntegrationServiceTestNotificationRefusalTests)), NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<IFeatureConfig<OidcConfig>>(),
            Substitute.For<IAuthorizationService>(),
            Substitute.For<ISystemClock>(),
            instances,
            refusals);
}
