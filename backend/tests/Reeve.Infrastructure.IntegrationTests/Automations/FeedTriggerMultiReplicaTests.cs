using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using StackExchange.Redis;
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("RedisIntegration")]
public sealed class FeedTriggerMultiReplicaTests : IAsyncLifetime, IClassFixture<PostgresContainerFixture>
{
    private readonly RedisContainerFixture _redisFixture;
    private IConnectionMultiplexer _mux = null!;
    private readonly List<WindowClaimRig> _rigs = [];
    private string _dbName = null!;
    private Guid _userId;
    private Guid _workflowId;
    private readonly Guid _triggerId = Guid.NewGuid();
    private readonly List<StateChangeTriggerPlugin> _triggers = [];
    private readonly List<WorkflowEngine> _engines = [];

    public FeedTriggerMultiReplicaTests(RedisContainerFixture redisFixture, PostgresContainerFixture pgFixture)
    {
        _redisFixture = redisFixture;
        _ = pgFixture;
    }

    public async ValueTask InitializeAsync()
    {
        _mux = await _redisFixture.ConnectAsync();
        _dbName = nameof(FeedTriggerMultiReplicaTests) + Guid.NewGuid().ToString("N");
        _userId = Guid.NewGuid();
        _workflowId = Guid.NewGuid();

        var db = TestDbContextFactory.Create(_dbName);

        db.SeedUser(_userId);

        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                new { id = "n1", blockTypeId = "counting-block" }
            },
            edges = new[]
            {
                new { id = "c0", sourceNodeId = "__workflow_input__", targetNodeId = "n1", mappings = Array.Empty<object>() }
            }
        });

        var workflow = SeededWorkflow.New(_workflowId, "MultiReplica", null,
            definition, null, null, true, _userId, DateTimeOffset.UtcNow);
        workflow.ConfigureConcurrency(WorkflowMode.Parallel, maxConcurrentRuns: 8, maxQueuedRuns: 0,
            WorkflowOverflowBehavior.Drop, DateTimeOffset.UtcNow);

#pragma warning disable CS0618
        var version = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1,
            workflow.SeededDefinition(), workflow.SeededInputParameters(),
            workflow.SeededOutputParameters(),
#pragma warning restore CS0618
            _userId, DateTimeOffset.UtcNow, isPublished: true, publishedAtUtc: DateTimeOffset.UtcNow);

        db.WorkflowStore().Workflows.Add(workflow);
        await db.SaveBothAsync();
        workflow.SetCurrentVersion(version, DateTimeOffset.UtcNow);
        db.WorkflowStore().WorkflowVersions.Add(version);
        await db.SaveBothAsync();
        await db.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var trigger in _triggers) await trigger.DisposeAsync();
        _engines.ForEach(engine => engine.Dispose());
        _rigs.ForEach(rig => rig.Dispose());
        await _mux.CloseAsync();
        _mux.Dispose();
    }

    private ReeveWorkflowFireDedup ReplicaDedup()
    {
        var rig = new WindowClaimRig(new RedisBackedClaims(_mux));
        _rigs.Add(rig);
        return new ReeveWorkflowFireDedup(rig.Claim, rig.Holder(_mux));
    }

    private (WorkflowEngine Engine, CountingPlugin Plugin) BuildReplica(IWorkflowFireDedup sharedDedup)
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(_ =>
        {
            var scope = Substitute.For<IServiceScope>();
            var sp = Substitute.For<IServiceProvider>();
            WorkflowContextForTests.ServedBy(
                sp, TestDbContextFactory.Create(_dbName, ensureFresh: false, ensureCreated: false));
            scope.ServiceProvider.Returns(sp);
            return scope;
        });

        var plugin = new CountingPlugin();

        var factory = Substitute.For<IWorkflowBlockFactory>();
        factory.BlockTypeId.Returns("counting-block");
        factory.DisplayName.Returns("Counting");
        factory.Description.Returns("Counting");
        factory.Category.Returns("Test");
        factory.Inputs.Returns(Array.Empty<BlockPortDefinition>());
        factory.Outputs.Returns(Array.Empty<BlockPortDefinition>());
        factory.Create().Returns(plugin);

        var registry = new WorkflowBlockRegistry([factory], [], true);

        var engine = TestWorkflowEngine.Create(
            scopeFactory,
            registry,
            NullLoggerFactory.Instance,
            TestDomainMetrics.Create(),
            Substitute.For<IWorkflowExecutionNotifier>(),
            Options.Create(new WorkflowOptions()),
            isMultiReplica: true,
            fireDedup: sharedDedup);

        return (engine, plugin);
    }

    [Fact]
    public async Task Parallel_one_physical_event_runs_once_across_three_replicas()
    {
        var dedup = ReplicaDedup();
        var replicas = Enumerable.Range(0, 3).Select(_ => BuildReplica(dedup)).ToList();

        var deviceId = Guid.NewGuid();
        var fireKey = FireDedupKey.ForState(new DeviceStateSnapshot(
            deviceId,
            deviceId.ToString("N"),
            "{\"temperature\":21}",
            DateTimeOffset.UtcNow,
            SourceTimestampUtc: new DateTimeOffset(2026, 6, 23, 10, 0, 0, TimeSpan.Zero)));

        await Task.WhenAll(replicas.Select(r =>
            r.Engine.ExecuteAsync(_workflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = fireKey }, null,
                cancellationToken: CancellationToken.None)));

        replicas.Sum(r => r.Plugin.Invocations).Should().Be(1,
            "the 3-replica fan-out of one physical event collapses to a single run");

        foreach (var r in replicas) r.Engine.Dispose();
    }

    [Fact]
    public async Task Parallel_later_distinct_event_starts_a_new_run()
    {
        var dedup = ReplicaDedup();
        var replicas = Enumerable.Range(0, 3).Select(_ => BuildReplica(dedup)).ToList();
        var deviceId = Guid.NewGuid();

        string KeyAt(DateTimeOffset obs) => FireDedupKey.ForState(new DeviceStateSnapshot(
            deviceId, deviceId.ToString("N"), "{\"temperature\":21}", DateTimeOffset.UtcNow,
            SourceTimestampUtc: obs))!;

        var keyX = KeyAt(new DateTimeOffset(2026, 6, 23, 10, 0, 0, TimeSpan.Zero));
        var keyY = KeyAt(new DateTimeOffset(2026, 6, 23, 10, 5, 0, TimeSpan.Zero));

        await Task.WhenAll(replicas.Select(r =>
            r.Engine.ExecuteAsync(_workflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = keyX }, null,
                cancellationToken: CancellationToken.None)));

        await Task.WhenAll(replicas.Select(r =>
            r.Engine.ExecuteAsync(_workflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = keyY }, null,
                cancellationToken: CancellationToken.None)));

        replicas.Sum(r => r.Plugin.Invocations).Should().Be(2,
            "two genuinely-distinct events both produce one run each");

        foreach (var r in replicas) r.Engine.Dispose();
    }

    [Fact]
    public async Task Event_two_button_presses_collapse_per_broadcast_and_admit_the_second_press()
    {
        var dedup = ReplicaDedup();
        var replicas = Enumerable.Range(0, 3).Select(_ => BuildReplica(dedup)).ToList();
        var deviceId = Guid.NewGuid();
        var stamp = deviceId.ToString("N");

        DeviceEventSnapshot Press(string lastSeen, int replicaMillis) => new(
            deviceId, "button.singleClick", new DeviceEventPayload(ButtonIndex: 2),
            new DateTimeOffset(2026, 6, 23, 9, 0, 0, replicaMillis, TimeSpan.Zero),
            RawPayload: $"{{\"action\":\"3_single\",\"src\":\"{stamp}\",\"last_seen\":\"{lastSeen}\"}}");

        var firstKeys = new[] { 111, 222, 333 }.Select(ms => FireDedupKey.ForEvent(Press("2026-06-23T09:00:00Z", ms))).ToList();
        firstKeys.Distinct().Should().HaveCount(1, "one broadcast yields one cluster-stable key across replicas");
        await Task.WhenAll(replicas.Select((r, i) =>
            r.Engine.ExecuteAsync(_workflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = firstKeys[i] }, null,
                cancellationToken: CancellationToken.None)));

        var secondKey = FireDedupKey.ForEvent(Press("2026-06-23T09:00:09Z", 444));
        secondKey.Should().NotBe(firstKeys[0], "a second physical press of the same button must produce a distinct key");
        await replicas[0].Engine.ExecuteAsync(_workflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = secondKey }, null,
            cancellationToken: CancellationToken.None);

        replicas.Sum(r => r.Plugin.Invocations).Should().Be(2,
            "the 3-replica fan-out of the first press collapses to one run, and the second distinct press runs");

        foreach (var r in replicas) r.Engine.Dispose();
    }

    [Fact]
    public async Task State_identical_untimed_edges_inside_the_window_run_twice_on_two_replicas()
    {
        var device = Guid.NewGuid();
        var (a, b) = (await FeedReplicaAsync(DeviceTrigger(device)), await FeedReplicaAsync(DeviceTrigger(device)));
        await BroadcastAsync([a, b], Motion(device, false));

        await BroadcastAsync([a, b], Motion(device, true));
        Runs(a, b).Should().Be(1, "one broadcast seen by two replicas runs once");

        await BroadcastAsync([a, b], Motion(device, false));
        await BroadcastAsync([b, a], Motion(device, true));
        Runs(a, b).Should().Be(2, "a second motion inside the window is a new edge, however identical its payload");
    }

    [Fact]
    public async Task A_replica_that_missed_earlier_edges_never_runs_a_later_one_twice()
    {
        var device = Guid.NewGuid();
        var (a, b) = (await FeedReplicaAsync(DeviceTrigger(device)), await FeedReplicaAsync(DeviceTrigger(device)));
        await BroadcastAsync([a, b], Motion(device, false));

        await BroadcastAsync([a], Motion(device, true));
        await BroadcastAsync([a], Motion(device, false));
        await BroadcastAsync([a], Motion(device, true));
        await BroadcastAsync([a, b], Motion(device, false));
        await BroadcastAsync([b, a], Motion(device, true));
        await BroadcastAsync([a, b], Motion(device, false));
        await BroadcastAsync([b, a], Motion(device, true));

        Runs(a, b).Should().Be(4, "each of the four edges runs once");
        b.Plugin.Invocations.Should().Be(0, "the lagging replica's copies are refused while the holder runs its repeats");
    }

    [Fact]
    public async Task Identical_helper_edges_emitted_on_two_replicas_both_run()
    {
        var helper = Guid.NewGuid();
        var trigger = new Dictionary<string, string> { ["helperId"] = helper.ToString(), ["toValue"] = "on" };
        var (a, b) = (await FeedReplicaAsync(trigger), await FeedReplicaAsync(trigger));

        await HelperEventState.EmitChangeAsync(a.Feed, helper, "hall", null, "off", "on", DateTimeOffset.UtcNow, CancellationToken.None);
        await HelperEventState.EmitChangeAsync(b.Feed, helper, "hall", null, "off", "on", DateTimeOffset.UtcNow.AddMilliseconds(1), CancellationToken.None);

        Runs(a, b).Should().Be(2, "each replica emitted its own change, and the emitter's time names it");
    }

    private sealed record FeedReplica(InfrastructureDeviceStateFeed Feed, WorkflowEngine Engine, CountingPlugin Plugin);

    private static Dictionary<string, string> DeviceTrigger(Guid device) => new()
    {
        ["deviceId"] = device.ToString(),
        ["canonicalCapabilityKey"] = "motion.detected",
        ["toValue"] = "true",
    };

    private async Task<FeedReplica> FeedReplicaAsync(Dictionary<string, string> config)
    {
        var dedup = ReplicaDedup();
        var (engine, plugin) = BuildReplica(dedup);
        var feed = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var window = TimeSpan.FromSeconds(new WorkflowOptions().Engine.FireDedupWindowSeconds);
        var trigger = new StateChangeTriggerPlugin(feed, config);
        _triggers.Add(trigger);
        _engines.Add(engine);
        await trigger.StartAsync(new TriggerContext(_userId, async (key, _, ct) =>
        {
            if (await dedup.TryClaimFireAsync(FireDedupKey.ScopedToTrigger(_triggerId, key)!, window, ct))
                await engine.ExecuteAsync(_workflowId, new ReeveWorkflow.Abstractions.WorkflowFire(), null, cancellationToken: ct);
        }), CancellationToken.None);
        return new FeedReplica(feed, engine, plugin);
    }

    private static async Task BroadcastAsync(IEnumerable<FeedReplica> replicas, DeviceStateSnapshot snapshot)
    {
        foreach (var replica in replicas)
            await replica.Feed.PublishAsync(snapshot, CancellationToken.None);
    }

    private static DeviceStateSnapshot Motion(Guid device, bool detected) =>
        new(device, device.ToString("N"), detected ? "{\"occupancy\":true}" : "{\"occupancy\":false}", DateTimeOffset.UtcNow)
        {
            CanonicalState = new Dictionary<string, string?> { ["motion.detected"] = detected ? "true" : "false" },
        };

    private static int Runs(params FeedReplica[] replicas) => replicas.Sum(r => r.Plugin.Invocations);

    [Fact]
    public async Task Shared_subscription_delivery_on_non_leader_replica_fires_exactly_once()
    {
        var dedup = ReplicaDedup();
        var replicas = Enumerable.Range(0, 3).Select(_ => BuildReplica(dedup)).ToList();

        var key = FireDedupKey.ForState(new DeviceStateSnapshot(
            Guid.NewGuid(), "z2m/sensor", "{\"t\":21}", DateTimeOffset.UtcNow,
            SourceTimestampUtc: new DateTimeOffset(2026, 6, 23, 11, 0, 0, TimeSpan.Zero)))!;

        var shardTarget = replicas[1];
        await shardTarget.Engine.ExecuteAsync(_workflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = key }, null,
            cancellationToken: CancellationToken.None);

        replicas.Sum(r => r.Plugin.Invocations).Should().Be(1,
            "the non-leader shard target fired the singleton shard delivery exactly once (no leader-only suppression, no over-collapse)");

        foreach (var r in replicas) r.Engine.Dispose();
    }

    private sealed class CountingPlugin : IWorkflowBlockPlugin
    {
        private int _invocations;
        public int Invocations => Volatile.Read(ref _invocations);

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs,
            WorkflowBlockContext context,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _invocations);
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
        }
    }
}
