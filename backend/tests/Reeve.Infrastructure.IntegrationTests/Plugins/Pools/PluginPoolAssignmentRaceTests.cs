using System.Text.Json;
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
using Reeve.Infrastructure.Onboarding;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

[Collection("InfrastructureIntegration")]
public sealed class PluginPoolAssignmentRaceTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>, IAsyncDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly DateTimeOffset Moment = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static readonly PluginDeclaration Declaration = new(
        PluginDeclarationSchema.Current,
        new PluginFactoryDescriptor("Fixture", "A fixture", PluginCategory.InputOutput, [], [], [], [], [], true),
        new PluginPartsDescriptor([], [], []));

    private readonly PoolReplicaDirectory directory = new(NullLogger<PoolReplicaDirectory>.Instance, TimeProvider.System);
    private readonly List<IDisposable> publications = [];
    private readonly string assemblyPath = Path.GetTempFileName();

    private readonly PooledStartIntegrationTests.StartedEgress startedEgress =
        PooledStartIntegrationTests.NewStartedEgress(world.Services.GetRequiredService<IServiceScopeFactory>());

    private PoolEgressAccess Egress => startedEgress.Access;

    public async ValueTask DisposeAsync()
    {
        await startedEgress.DisposeAsync();
        foreach (var publication in publications)
        {
            publication.Dispose();
        }

        File.Delete(assemblyPath);
    }

    [Fact]
    public async Task Two_assignments_of_an_unassigned_type_meet_at_the_write_and_one_is_refused()
    {
        var typeId = NewTypeId();
        var first = await NewPoolAsync();
        var second = await NewPoolAsync();
        PublishPool(first);
        PublishPool(second);
        var actor = Guid.NewGuid();
        using var bothReadTheRow = new Barrier(2);

        IReadOnlyList<string?> outcomes = [];
        var entries = await world.CapturedAsync(async _ =>
        {
            outcomes = await Task.WhenAll(
                AssignAsync(actor, typeId, first, new MeetingClock(bothReadTheRow)),
                AssignAsync(actor, typeId, second, new MeetingClock(bothReadTheRow))).WaitAsync(HangGuard);
        });

        AssertOneRefusedAsChanged(outcomes);
        entries.Where(entry => entry.Key == typeId).Should().HaveCount(1, "only the request that was answered wrote");
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.PluginPoolAssignments.AsNoTracking().SingleAsync(a => a.PluginTypeId == typeId);
        var winner = outcomes[0] is null ? first : second;
        row.PoolId.Should().Be(winner);
        (await AssignedAuditsAsync(db, actor)).Should().ContainSingle();
    }

    [Fact]
    public async Task Two_moves_of_an_assigned_type_meet_at_the_write_and_one_is_refused()
    {
        var typeId = NewTypeId();
        var from = await NewPoolAsync();
        var first = await NewPoolAsync();
        var second = await NewPoolAsync();
        PublishPool(first);
        PublishPool(second);
        await SeedAssignmentAsync(typeId, from);
        var actor = Guid.NewGuid();
        using var bothReadTheRow = new Barrier(2);

        var outcomes = await Task.WhenAll(
            AssignAsync(actor, typeId, first, new MeetingClock(bothReadTheRow)),
            AssignAsync(actor, typeId, second, new MeetingClock(bothReadTheRow))).WaitAsync(HangGuard);

        AssertOneRefusedAsChanged(outcomes);
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.PluginPoolAssignments.AsNoTracking().SingleAsync(a => a.PluginTypeId == typeId);
        row.PoolId.Should().Be(outcomes[0] is null ? first : second);
        var audit = (await AssignedAuditsAsync(db, actor)).Should().ContainSingle().Which;
        FromPoolOf(audit).Should().Be(from);
    }

    [Fact]
    public async Task A_move_to_the_default_pool_and_a_move_elsewhere_meet_at_the_write_and_one_is_refused()
    {
        var typeId = NewTypeId();
        var from = await NewPoolAsync();
        var elsewhere = await NewPoolAsync();
        PublishPool(PoolIds.Default);
        PublishPool(elsewhere);
        await SeedAssignmentAsync(typeId, from);
        var actor = Guid.NewGuid();
        using var bothReadTheRow = new Barrier(2);

        var outcomes = await Task.WhenAll(
            AssignAsync(actor, typeId, PoolIds.Default, new MeetingClock(bothReadTheRow)),
            AssignAsync(actor, typeId, elsewhere, new MeetingClock(bothReadTheRow))).WaitAsync(HangGuard);

        AssertOneRefusedAsChanged(outcomes);
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rows = await db.PluginPoolAssignments.AsNoTracking().Where(a => a.PluginTypeId == typeId).ToListAsync();
        if (outcomes[0] is null)
        {
            rows.Should().BeEmpty("the move to the default pool won");
        }
        else
        {
            rows.Should().ContainSingle().Which.PoolId.Should().Be(elsewhere);
        }

        (await AssignedAuditsAsync(db, actor)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_pool_deleted_before_the_assignment_is_written_answers_pool_unknown()
    {
        var typeId = NewTypeId();
        var pool = await NewPoolAsync();
        PublishPool(pool);
        var actor = Guid.NewGuid();
        using var held = new HoldingClock();

        var assignment = AssignAsync(actor, typeId, pool, held);
        await held.Reached.WaitAsync(HangGuard);
        await DeleteAsync(actor, pool, Substitute.For<IExternalPoolSessions>());
        held.Release();
        var outcome = await assignment.WaitAsync(HangGuard);

        outcome.Should().Be(PoolAssignmentRefusals.PoolUnknownCode);
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginPoolAssignments.AsNoTracking().CountAsync(a => a.PluginTypeId == typeId)).Should().Be(0);
        (await AssignedAuditsAsync(db, actor)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_assignment_written_while_a_deletion_is_held_at_its_write_answers_pool_has_types()
    {
        var typeId = NewTypeId();
        var pool = await NewPoolAsync();
        PublishPool(pool);
        var actor = Guid.NewGuid();
        var sessions = Substitute.For<IExternalPoolSessions>();
        using var held = new HoldingClock();

        var deletion = DeleteAsync(actor, pool, sessions, held);
        await held.Reached.WaitAsync(HangGuard);
        (await AssignAsync(actor, typeId, pool, null)).Should().BeNull();
        held.Release();
        var refused = await deletion.WaitAsync(HangGuard);

        refused!.Code.Should().Be(PoolRequestRefusals.PoolHasTypesCode);
        refused.Message.Should().Contain(typeId);
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginPools.AsNoTracking().CountAsync(p => p.Id == pool)).Should().Be(1);
        await sessions.DidNotReceiveWithAnyArgs().CloseAsync(default!, default!);
    }

    [Fact]
    public async Task A_removal_of_a_row_that_another_request_moved_is_a_lost_optimistic_race()
    {
        var typeId = NewTypeId();
        var from = await NewPoolAsync();
        var elsewhere = await NewPoolAsync();
        await SeedAssignmentAsync(typeId, from);
        await using var removingScope = world.Scope();
        var removing = removingScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var movingScope = world.Scope();
        var moving = movingScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var stale = await removing.PluginPoolAssignments.SingleAsync(a => a.PluginTypeId == typeId);
        (await moving.PluginPoolAssignments.SingleAsync(a => a.PluginTypeId == typeId)).MoveTo(elsewhere, Moment);
        await moving.SaveChangesAsync();
        removing.PluginPoolAssignments.Remove(stale);

        var act = () => removing.SaveChangesAsync();

        var race = (await act.Should().ThrowAsync<DbUpdateConcurrencyException>()).Which;
        DatabaseContention.IsLostOptimisticRace(race).Should().BeTrue();
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync(a => a.PluginTypeId == typeId)).PoolId.Should().Be(elsewhere);
    }

    private static void AssertOneRefusedAsChanged(IReadOnlyList<string?> outcomes)
    {
        outcomes.Count(outcome => outcome is null).Should().Be(1, "exactly one request is answered");
        outcomes.Single(outcome => outcome is not null).Should().Be(PoolAssignmentRefusals.AssignmentChangedCode);
    }

    private static string NewTypeId() => $"acme-pooled-{Guid.NewGuid():N}"[..30];

    private static Task<List<Reeve.Domain.Entities.AuditEntry>> AssignedAuditsAsync(ReeveDbContext db, Guid actor) =>
        db.AuditEntries.AsNoTracking()
            .Where(entry => entry.EventType == PluginPoolService.AssignedAuditEvent && entry.UserId == actor)
            .ToListAsync();

    private static string FromPoolOf(Reeve.Domain.Entities.AuditEntry audit) =>
        JsonElement.Parse(audit.MetadataJson!).GetProperty("fromPoolId").GetString()!;

    private async Task<string> NewPoolAsync()
    {
        var id = $"pool-{Guid.NewGuid():N}"[..20];
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginPools.Add(new PluginPool(id, "Pool", "hash", Moment));
        await db.SaveChangesAsync();
        return id;
    }

    private async Task SeedAssignmentAsync(string typeId, string poolId)
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(typeId, poolId, Moment));
        await db.SaveChangesAsync();
    }

    private void PublishPool(string poolId)
    {
        var replica = new PoolReplica(poolId, PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), CancellationToken.None);
        publications.Add(directory.Publish(replica, _ => { }, CancellationToken.None));
    }

    private Task<string?> AssignAsync(Guid actor, string typeId, string poolId, ISystemClock? clock) =>
        Task.Run(async () =>
        {
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            try
            {
                await Service(db, typeId, clock, Substitute.For<IExternalPoolSessions>())
                    .AssignAsync(actor, typeId, poolId);
                return null;
            }
            catch (PoolAssignmentRefusedException refused)
            {
                return refused.Code;
            }
        });

    private Task<PluginPoolRefusedException?> DeleteAsync(
        Guid actor, string poolId, IExternalPoolSessions sessions, ISystemClock? clock = null) =>
        Task.Run(async () =>
        {
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            try
            {
                await Service(db, NewTypeId(), clock, sessions).DeleteAsync(actor, poolId);
                return null;
            }
            catch (PluginPoolRefusedException refused)
            {
                return refused;
            }
        });

    private PluginPoolService Service(ReeveDbContext db, string typeId, ISystemClock? clock, IExternalPoolSessions sessions)
    {
        var fixedClock = Substitute.For<ISystemClock>();
        fixedClock.UtcNow.Returns(Moment);
        var view = Substitute.For<IConfigView<PluginTypeState>>();
        view.TryGet().Returns((PluginTypeState?)null);
        var factory = new PooledPluginFactories(
                InertTypeVerification.Instance,
                new PluginAssemblyHashes(NullLogger<PluginAssemblyHashes>.Instance),
                InertFileOffers.Instance,
                directory,
                new FixedPoolAssignments(),
                new PoolCalls(() => directory, TestPoolLaunches.Child()),
                new PooledBindings(),
                TimeProvider.System,
                Egress,
                NullLoggerFactory.Instance,
                Options.Create(new PluginsOptions()),
                new PooledCallBudgets(Options.Create(new DeviceOnboardingServiceOptions()), Options.Create(new WorkloadObservationReplicationOptions())),
                new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance))
            .Create(typeId, "1.0.0", assemblyPath, Declaration);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [typeId] = factory },
            new DiscoveryMatcherIndex([]));
        return new PluginPoolService(
            db, Substitute.For<IAuthorizationService>(), clock ?? fixedClock, registry, directory, view,
            DeploymentCapabilities.All, directory, sessions, Substitute.For<IOwnershipCoordinationMode>(),
            Substitute.For<IPoolPlacements>(), Substitute.For<IFeatureConfig<PoolsConfig>>(), TestPoolLaunches.Child(), TestPoolLaunches.ChildFailures(),
            new Reeve.Infrastructure.Cluster.ReplicaIdentity("replica-A"), () => Substitute.For<Reeve.Application.ReplicaStatus.IPoolHostTable>(), () => Substitute.For<Reeve.Infrastructure.Plugins.Pools.IPoolHostRefusals>(), () => NoAssignmentForward.Instance);
    }

    private sealed class MeetingClock(Barrier barrier) : ISystemClock
    {
        private int met;

        public DateTimeOffset UtcNow
        {
            get
            {
                if (Interlocked.Exchange(ref met, 1) == 0 && !barrier.SignalAndWait(HangGuard))
                {
                    throw new TimeoutException("The other request did not reach its write.");
                }

                return Moment;
            }
        }
    }

    private sealed class HoldingClock : ISystemClock, IDisposable
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim released = new();
        private int met;

        public Task Reached => reached.Task;

        public void Release() => released.Set();

        public void Dispose() => released.Dispose();

        public DateTimeOffset UtcNow
        {
            get
            {
                if (Interlocked.Exchange(ref met, 1) == 0)
                {
                    reached.SetResult();
                    if (!released.Wait(HangGuard))
                    {
                        throw new TimeoutException("The held request was never released.");
                    }
                }

                return Moment;
            }
        }
    }
}
