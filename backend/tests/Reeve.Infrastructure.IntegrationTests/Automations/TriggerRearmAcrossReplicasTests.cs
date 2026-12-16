using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.IntegrationTests.Cluster;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("RedisIntegration")]
public sealed class TriggerRearmAcrossReplicasTests : IAsyncLifetime, IClassFixture<PostgresContainerFixture>
{
    private static readonly TimeSpan Promptly = TimeSpan.FromSeconds(5);

    private readonly RedisContainerFixture redisFixture;
    private readonly List<IAsyncDisposable> disposables = [];
    private string dbName = null!;
    private Guid userId;
    private Guid firstWorkflowId;
    private Guid secondWorkflowId;

    public TriggerRearmAcrossReplicasTests(RedisContainerFixture redisFixture, PostgresContainerFixture pgFixture)
    {
        this.redisFixture = redisFixture;
        _ = pgFixture;
    }

    public async ValueTask InitializeAsync()
    {
        dbName = nameof(TriggerRearmAcrossReplicasTests) + Guid.NewGuid().ToString("N");
        userId = Guid.NewGuid();
        await using var db = TestDbContextFactory.Create(dbName);
        db.SeedUser(userId);
        firstWorkflowId = await SeedWorkflowAsync(db, "Porch light");
        secondWorkflowId = await SeedWorkflowAsync(db, "Porch siren");
    }

    public async ValueTask DisposeAsync()
    {
        for (var i = disposables.Count - 1; i >= 0; i--)
            await disposables[i].DisposeAsync();
    }



    [Fact]
    public async Task A_rebind_on_one_replica_keeps_every_arm_and_a_fire_on_any_replica_runs_the_new_workflow()
    {
        var automationId = await SeedAutomationAsync("DeviceEvent");
        var host = await StartTriggerHostAsync("replica-host");
        var deaf = await StartFeedLaneAsync("replica-deaf");
        var edge = await StartEdgeAsync("replica-edge");
        var hostArm = (await host.Factory.WaitUntilArmedAsync(1, "the host arms the trigger")).Single();
        var deafArm = (await deaf.Factory.WaitUntilArmedAsync(1, "the deaf replica arms the trigger")).Single();

        await edge.Service.UpdateAutomationAsync(userId, automationId,
            new UpdateAutomationRequest("Porch", null, secondWorkflowId, null));

        await deafArm.FireAsync();
        await hostArm.FireAsync();
        await deaf.Dispatcher.RunsFinishedAsync();
        await host.Dispatcher.RunsFinishedAsync();

        host.Factory.Armed.Should().ContainSingle().Which.IsRunning.Should().BeTrue();
        deaf.Factory.Armed.Should().ContainSingle().Which.IsRunning.Should().BeTrue();
        foreach (var engine in new[] { host.Engine, deaf.Engine })
        {
            await engine.Received(1).ExecuteAsync(secondWorkflowId, Arg.Any<WorkflowFire?>(),
                Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>());
            await engine.DidNotReceive().ExecuteAsync(firstWorkflowId, Arg.Any<WorkflowFire?>(),
                Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>());
        }
    }

    private async Task<Guid> SeedWorkflowAsync(Reeve.Infrastructure.Persistence.ReeveDbContext db, string name)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), name, null, "{}", null, null, true, userId, DateTimeOffset.UtcNow, null);
        await db.SeedWorkflowAsync(workflow);
        return workflow.Id;
    }

    private async Task<Guid> SeedAutomationAsync(string triggerTypeId)
    {
        await using var db = TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false);
        var automation = new Automation(
            Guid.NewGuid(), "Porch", null, firstWorkflowId, null, true, false, userId, DateTimeOffset.UtcNow);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(
            Guid.NewGuid(), automation.Id, triggerTypeId, "{}", true, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        return automation.Id;
    }

    private async Task<TriggerReplica> StartTriggerHostAsync(string replicaId)
    {
        var replica = await StartReplicaAsync(replicaId);
        await StartHostOnAsync(replica);
        return replica;
    }

    private static async Task<TriggerHostOwnedUnit> StartHostOnAsync(TriggerReplica replica)
    {
        var unit = new TriggerHostOwnedUnit(replica.Runner);
        await unit.StartAsync(CancellationToken.None);
        replica.OnDispose(() => unit.StopAsync(CancellationToken.None));
        return unit;
    }

    private async Task<TriggerReplica> StartFeedLaneAsync(string replicaId)
    {
        var replica = await StartReplicaAsync(replicaId);
        var stop = new CancellationTokenSource();
        var loop = Task.Run(() => replica.Runner.RunSyncLoopAsync(TriggerLoop.EveryReplica, TimeSpan.FromSeconds(30), stop.Token));
        replica.OnDispose(async () =>
        {
            await stop.CancelAsync();
            await loop;
            await replica.Runner.StopFeedDrivenTriggersAsync();
            stop.Dispose();
        });
        return replica;
    }

    private async Task<TriggerReplica> StartReplicaAsync(string replicaId)
    {
        var (redis, bus) = await ConnectAsync(replicaId);
        var scopes = ScopesOverSharedDatabase();
        var reloader = TestTriggerSync.Reloader();
        var dispatcher = await TestTriggerRunDispatcher.StartedAsync();
        var factory = new RecordingFactory("Pulse", "DeviceEvent");
        var engine = Substitute.For<IWorkflowEngine>();
        var runner = new TriggerSyncRunner(
            scopes, new TriggerPluginRegistry(factory.PerType, []), engine, reloader, new SafeModeState(false, null),
            NullLogger<TriggerSyncRunner>.Instance, dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(scopes),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopes), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        var replica = new TriggerReplica(factory, engine, dispatcher, runner);
        replica.OnDispose(async () =>
        {
            await dispatcher.StopAndDisposeAsync();
            bus.Dispose();
            await redis.CloseAsync();
            redis.Dispose();
        });
        disposables.Add(replica);
        return replica;
    }

    private async Task<EdgeReplica> StartEdgeAsync(string replicaId)
    {
        var (redis, bus) = await ConnectAsync(replicaId);
        var db = TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        var registry = new TriggerPluginRegistry(new RecordingFactory("Pulse", "DeviceEvent").PerType, []);
        var service = new AutomationService(
            db, WorkflowContextForTests.SharingStoreWith(db), clock,
            registry, TestTriggerConfigProtector.For(registry),
            new TriggerStateConditionRegistry([]), modelRevalidator: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), auditWriter: NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>());
        var edge = new EdgeReplica(service, async () =>
        {
            await db.DisposeAsync();
            bus.Dispose();
            await redis.CloseAsync();
            redis.Dispose();
        });
        disposables.Add(edge);
        return edge;
    }

    private async Task<(IConnectionMultiplexer Redis, RedisClusterBus Bus)> ConnectAsync(string replicaId)
    {
        var redis = await redisFixture.ConnectAsync();
        var bus = new RedisClusterBus(
            redis, new StubReplicaIdentity(replicaId), TestDomainMetrics.Create(), NullLogger<RedisClusterBus>.Instance);
        return (redis, bus);
    }

    private IServiceScopeFactory ScopesOverSharedDatabase()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(_ =>
        {
            var db = TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false);
            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(Reeve.Infrastructure.Persistence.ReeveDbContext)).Returns(db);
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            scope.When(s => s.Dispose()).Do(_ => db.Dispose());
            return scope;
        });
        return scopes;
    }

    private sealed class TriggerReplica(
        RecordingFactory factory, IWorkflowEngine engine, TriggerRunDispatcher dispatcher, TriggerSyncRunner runner)
        : IAsyncDisposable
    {
        private readonly List<Func<Task>> onDispose = [];

        public RecordingFactory Factory { get; } = factory;
        public IWorkflowEngine Engine { get; } = engine;
        public TriggerRunDispatcher Dispatcher { get; } = dispatcher;
        public TriggerSyncRunner Runner { get; } = runner;

        public void OnDispose(Func<Task> step) => onDispose.Add(step);

        public async ValueTask DisposeAsync()
        {
            for (var i = onDispose.Count - 1; i >= 0; i--)
                await onDispose[i]();
        }
    }

    private sealed class EdgeReplica(AutomationService service, Func<Task> dispose) : IAsyncDisposable
    {
        public AutomationService Service { get; } = service;

        public async ValueTask DisposeAsync() => await dispose();
    }

    private sealed class RecordingFactory
    {
        private readonly List<RecordingPlugin> armed = [];

        public RecordingFactory(params string[] triggerTypeIds) =>
            PerType = triggerTypeIds.Select(id => (ITriggerPluginFactory)new TypeFactory(id, this)).ToArray();

        public ITriggerPluginFactory[] PerType { get; }

        public List<RecordingPlugin> Armed
        {
            get { lock (armed) return [.. armed.Where(plugin => plugin.Context is not null)]; }
        }

        public async Task<List<RecordingPlugin>> WaitUntilArmedAsync(int count, string because)
        {
            var deadline = DateTimeOffset.UtcNow + Promptly;
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            while (Armed.Count != count)
            {
                if (DateTimeOffset.UtcNow > deadline)
                    throw new TimeoutException($"Timed out waiting until {because}: {Armed.Count} arm(s), not {count}.");
                await Task.Delay(50);
            }
            return Armed;
        }

        private RecordingPlugin Record(IReadOnlyDictionary<string, string> config)
        {
            var plugin = new RecordingPlugin(Guid.Parse(config[TriggerSyncRunner.ReservedTriggerIdKey]));
            lock (armed) armed.Add(plugin);
            return plugin;
        }

        private sealed class TypeFactory(string triggerTypeId, RecordingFactory owner) : ITriggerPluginFactory
        {
            public string TriggerTypeId { get; } = triggerTypeId;
            public string DisplayName => TriggerTypeId;
            public string Description => TriggerTypeId;
            public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

            public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => owner.Record(config);
        }
    }

    private sealed class RecordingPlugin(Guid triggerId) : ITriggerPlugin
    {
        public Guid TriggerId { get; } = triggerId;
        public TriggerContext? Context { get; private set; }
        public bool IsRunning { get; private set; }

        public Task FireAsync() => Context!.FireAsync(null, null, CancellationToken.None);

        public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
        {
            Context = context;
            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            IsRunning = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
