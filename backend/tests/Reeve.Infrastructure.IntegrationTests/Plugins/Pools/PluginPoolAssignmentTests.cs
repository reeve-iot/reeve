using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.IntegrationTests.ClusterCapture;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Onboarding;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

[Collection("InfrastructureIntegration")]
public sealed class PluginPoolAssignmentTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>, IAsyncDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly DateTimeOffset Moment = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private readonly PoolReplicaDirectory directory = new(NullLogger<PoolReplicaDirectory>.Instance, TimeProvider.System);
    private readonly List<IDisposable> publications = [];
    private readonly string assemblyPath = Path.GetTempFileName();

    private PooledStartIntegrationTests.StartedEgress? startedEgress;

    private PoolEgressAccess Egress =>
        (startedEgress ??= PooledStartIntegrationTests.NewStartedEgress(world.Services.GetRequiredService<IServiceScopeFactory>())).Access;

    public async ValueTask DisposeAsync()
    {
        if (startedEgress is not null)
        {
            await startedEgress.DisposeAsync();
        }

        foreach (var publication in publications)
        {
            publication.Dispose();
        }

        File.Delete(assemblyPath);
    }

    [Fact]
    public async Task An_assignment_to_a_connected_pool_that_verifies_writes_the_row_and_the_audit_in_one_save_and_one_change_log_entry()
    {
        var pluginTypeId = NewTypeId();
        var pool = await NewPoolAsync();
        PublishPool(pool);
        var actor = Guid.NewGuid();

        var entries = await world.CapturedAsync(async db =>
        {
            await new TypeUnderTest(this, pluginTypeId).Service(db).AssignAsync(actor, pluginTypeId, pool).WaitAsync(HangGuard);
        });

        entries.Should().Equal([("plugin_pool_assignment", pluginTypeId)], "the one save wrote one assignment row");
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync(a => a.PluginTypeId == pluginTypeId)).PoolId.Should().Be(pool);
        var audit = await db.AuditEntries.AsNoTracking()
            .SingleAsync(entry => entry.EventType == PluginPoolService.AssignedAuditEvent && entry.UserId == actor);
        audit.MetadataJson.Should().Contain(pluginTypeId).And.Contain(pool);
    }

    [Fact]
    public async Task Moving_a_type_to_another_pool_changes_its_one_row_in_one_change_log_entry()
    {
        var pluginTypeId = NewTypeId();
        var first = await NewPoolAsync();
        var second = await NewPoolAsync();
        PublishPool(first);
        PublishPool(second);
        await world.CapturedAsync(db => new TypeUnderTest(this, pluginTypeId).Service(db).AssignAsync(Guid.NewGuid(), pluginTypeId, first).WaitAsync(HangGuard));

        var entries = await world.CapturedAsync(db =>
            new TypeUnderTest(this, pluginTypeId).Service(db).AssignAsync(Guid.NewGuid(), pluginTypeId, second).WaitAsync(HangGuard));

        entries.Should().Equal([("plugin_pool_assignment", pluginTypeId)], "moving the row is a change of the aggregate");
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync(a => a.PluginTypeId == pluginTypeId)).PoolId.Should().Be(second);
    }

    [Fact]
    public async Task A_pool_id_with_no_row_is_refused_as_unknown_and_writes_nothing()
    {
        var pluginTypeId = NewTypeId();
        PublishPool("never-registered");
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var act = () => new TypeUnderTest(this, pluginTypeId).Service(db).AssignAsync(Guid.NewGuid(), pluginTypeId, "never-registered").WaitAsync(HangGuard);

        (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which.Code.Should().Be(PoolAssignmentRefusals.PoolUnknownCode);
        (await db.PluginPoolAssignments.AsNoTracking().CountAsync(a => a.PluginTypeId == pluginTypeId)).Should().Be(0);
    }

    [Fact]
    public async Task Deleting_a_pool_row_that_an_assignment_names_is_refused_by_the_database()
    {
        var pool = await NewPoolAsync();
        await using (var seed = world.Scope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginPoolAssignments.Add(new PluginPoolAssignment($"held-by-{pool}", pool, Moment));
            await db.SaveChangesAsync();
        }

        await using var scope = world.Scope();
        var context = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        context.PluginPools.Remove(await context.PluginPools.SingleAsync(p => p.Id == pool));

        var act = () => context.SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    private static string NewTypeId() => $"acme-pooled-{Guid.NewGuid():N}"[..30];

    private async Task<string> NewPoolAsync()
    {
        var id = $"pool-{Guid.NewGuid():N}"[..20];
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginPools.Add(new PluginPool(id, "Pool", "hash", Moment));
        await db.SaveChangesAsync();
        return id;
    }

    private void PublishPool(string poolId)
    {
        var replica = new PoolReplica(poolId, PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), CancellationToken.None);
        publications.Add(directory.Publish(replica, _ => { }, CancellationToken.None));
    }

    private sealed class TypeUnderTest
    {
        private static readonly PluginDeclaration Declaration = new(
            PluginDeclarationSchema.Current,
            new PluginFactoryDescriptor("Fixture", "A fixture", PluginCategory.InputOutput, [], [], [], [], [], true),
            new PluginPartsDescriptor([], [], []));

        private readonly PluginPoolAssignmentTests owner;
        private readonly PluginRegistry registry;

        public TypeUnderTest(PluginPoolAssignmentTests owner, string pluginTypeId)
        {
            this.owner = owner;
            var factory = new PooledPluginFactories(
                    InertTypeVerification.Instance,
                    new PluginAssemblyHashes(NullLogger<PluginAssemblyHashes>.Instance),
                    InertFileOffers.Instance,
                    owner.directory,
                    new FixedPoolAssignments(),
                    new PoolCalls(() => owner.directory),
                    new PooledBindings(),
                    TimeProvider.System,
                    owner.Egress,
                    NullLoggerFactory.Instance,
                    Options.Create(new PluginsOptions()),
                    new PooledCallBudgets(Options.Create(new DeviceOnboardingServiceOptions()), Options.Create(new WorkloadObservationReplicationOptions())),
                    new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance),
                    new Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras.ViewerHomes(new Reeve.Infrastructure.Cluster.ReplicaIdentity("test-replica"), _ => true))
                .Create(pluginTypeId, "1.0.0", owner.assemblyPath, Declaration);
            registry = new PluginRegistry(
                new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [pluginTypeId] = factory },
                new DiscoveryMatcherIndex([]));
        }

        public PluginPoolService Service(ReeveDbContext db)
        {
            var clock = Substitute.For<ISystemClock>();
            clock.UtcNow.Returns(Moment);
            var view = Substitute.For<IConfigView<PluginTypeState>>();
            view.TryGet().Returns((PluginTypeState?)null);
            return new PluginPoolService(
                db, Substitute.For<IAuthorizationService>(), clock, registry, owner.directory, view, DeploymentCapabilities.All,
                owner.directory, Substitute.For<IExternalPoolSessions>(), Substitute.For<IOwnershipCoordinationMode>(),
                Substitute.For<IPoolPlacements>(), new PoolFailures(),
            new Reeve.Infrastructure.Cluster.ReplicaIdentity("replica-A"), () => Substitute.For<Reeve.Application.ReplicaStatus.IPoolHostTable>(), () => Substitute.For<Reeve.Infrastructure.Plugins.Pools.IPoolHostRefusals>(), () => NoAssignmentForward.Instance, new FixedPartsPlacement(),
                Substitute.For<Reeve.Infrastructure.Applications.IWorkloadApplicationService>(), new PoolTokenProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()), Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(), Substitute.For<Reeve.Workloads.Abstractions.IWorkloadOperationsService>(), Substitute.For<Reeve.Workloads.Abstractions.IActiveWorkloadIntentProvider>(), () => Reeve.Tests.Shared.NoPoolClients.Instance);
        }
    }
}
