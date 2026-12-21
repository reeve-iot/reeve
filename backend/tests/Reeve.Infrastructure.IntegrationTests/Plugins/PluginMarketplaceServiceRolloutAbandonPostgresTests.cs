using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Core;
using Reeve.Workloads.EntityFrameworkCore;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginMarketplaceServiceRolloutAbandonPostgresTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Abandoning_one_instances_intent_makes_the_subscription_await_the_version_every_instance_of_the_type_rolls()
    {
        var db = TestDbContextFactory.Create(
            nameof(Abandoning_one_instances_intent_makes_the_subscription_await_the_version_every_instance_of_the_type_rolls));
        var workloads = db.Workloads();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), first, "matter", "controller", Now));
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), second, "matter", "controller", Now));
        var staged = WorkloadUpdateIntent.Create(Guid.NewGuid(), first, "6.1.0", "6.2.0", Now);
        var clicked = WorkloadUpdateIntent.Create(Guid.NewGuid(), second, "6.1.0", "6.2.0", Now);
        workloads.WorkloadUpdateIntents.AddRange(staged, clicked);
        await workloads.SaveChangesAsync();
        var repositoryId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(
            repositoryId, "registry.example/reeve/reeve-plugin-matter", "Matter", null, true,
            PluginRepositoryProvider.Oci, Guid.NewGuid(), Now));
        var sub = new PluginAutoUpdateSubscription(
            Guid.NewGuid(), "matter", repositoryId, "6.1.0", PluginAutoUpdateMode.FollowLatestMinor, Now);
        db.PluginAutoUpdateSubscriptions.Add(sub);
        await db.SaveChangesAsync();
        var audit = Substitute.For<IAuditWriter>();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var service = new PluginMarketplaceService(
            db, Substitute.For<IAuthorizationService>(), audit, clock, Substitute.For<IPluginRepositoryService>(),
            NullLogger<PluginMarketplaceService>.Instance,
            new ActivePluginUpdates(workloads, new WorkloadActiveIntentProvider(new WorkloadUpdateIntentRepository(workloads)), new FixedBackendSilos(1)), null, trustedKeysSource: new DbTrustedKeysSource(db), indexes: new IndexesConfigFromRows(db), deploymentCapabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);

        await service.RecordRolloutAbandonedAsync(clicked.Id, rollbackRequested: true);

        sub.AutoUpdateAttemptVersion.Should().Be("6.2.0");
        sub.AutoUpdateAttemptStartedUtc.Should().Be(Now);
    }
}
