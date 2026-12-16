using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Application.Bootstrap;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class FireDedupScopeTests : IAsyncDisposable
{
    private readonly string _store = $"fire-dedup-scope-{Guid.NewGuid():N}";
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _deviceId = Guid.NewGuid();
    private readonly ClaimOnceFireDedup _dedup = new();
    private readonly ConcurrentBag<string> _ranNodes = [];
    private readonly List<Replica> _replicas = [];

    [Theory]
    [InlineData(WorkflowMode.Parallel)]
    [InlineData(WorkflowMode.Queued)]
    [InlineData(WorkflowMode.Restart)]
    public async Task One_event_matching_two_automations_runs_both_on_a_multi_replica_host(WorkflowMode mode)
    {
        await SeedAutomationAsync("a", mode);
        await SeedAutomationAsync("b", mode);
        var replica = await StartReplicaAsync();

        await replica.Feed.PublishAsync(Press(), CancellationToken.None);
        await replica.Dispatcher.RunsFinishedAsync();

        _ranNodes.Should().BeEquivalentTo(["a", "b"],
            "the event is one fire of each automation, and only a sibling replica's copy of it is a duplicate");
    }

    [Fact]
    public async Task One_event_matching_two_automations_of_one_workflow_runs_it_twice()
    {
        var workflowId = await SeedWorkflowAsync("a", WorkflowMode.Parallel);
        await SeedAutomationAsync(workflowId, triggers: 1);
        await SeedAutomationAsync(workflowId, triggers: 1);
        var replica = await StartReplicaAsync();

        await replica.Feed.PublishAsync(Press(), CancellationToken.None);
        await replica.Dispatcher.RunsFinishedAsync();

        _ranNodes.Should().BeEquivalentTo(["a", "a"], "a single replica runs the shared workflow once per automation");
    }

    [Fact]
    public async Task One_event_matching_two_triggers_of_one_automation_fires_both()
    {
        await SeedAutomationAsync(await SeedWorkflowAsync("a", WorkflowMode.Parallel), triggers: 2);
        var replica = await StartReplicaAsync();

        await replica.Feed.PublishAsync(Press(), CancellationToken.None);
        await replica.Dispatcher.RunsFinishedAsync();

        _ranNodes.Should().BeEquivalentTo(["a", "a"], "a single replica runs the automation once per trigger that fired");
    }

    [Fact]
    public async Task One_event_reaching_three_replicas_runs_each_automation_once()
    {
        await SeedAutomationAsync("a", WorkflowMode.Parallel);
        await SeedAutomationAsync("b", WorkflowMode.Parallel);
        var replicas = new List<Replica>();
        for (var i = 0; i < 3; i++) replicas.Add(await StartReplicaAsync());

        var press = Press();
        await Task.WhenAll(replicas.Select(r => r.Feed.PublishAsync(press, CancellationToken.None)));
        foreach (var replica in replicas) await replica.Dispatcher.RunsFinishedAsync();

        _ranNodes.Should().BeEquivalentTo(["a", "b"],
            "every replica must derive the same key for one (event, automation), or the fan-out runs three times");
    }

    [Fact]
    public async Task Same_fire_on_two_clustered_replicas_runs_once()
    {
        await SeedAutomationAsync("a", WorkflowMode.Parallel);
        var replicas = new[] { await StartReplicaAsync(), await StartReplicaAsync() };
        var press = Press();

        await Task.WhenAll(replicas.Select(replica => replica.Feed.PublishAsync(press, CancellationToken.None)));
        foreach (var replica in replicas) await replica.Dispatcher.RunsFinishedAsync();

        _ranNodes.Should().ContainSingle().Which.Should().Be("a");
        _dedup.Calls.Should().Be(2);
    }

    [Fact]
    public async Task A_lone_replica_claims_every_fire_and_drops_a_repeat_of_one()
    {
        await SeedAutomationAsync("a", WorkflowMode.Parallel);
        var replica = await StartReplicaAsync();
        var press = Press();

        await replica.Feed.PublishAsync(press, CancellationToken.None);
        await replica.Feed.PublishAsync(press, CancellationToken.None);
        await replica.Dispatcher.RunsFinishedAsync();

        _ranNodes.Should().ContainSingle().Which.Should().Be("a");
        _dedup.Calls.Should().Be(2);
    }

    [Fact]
    public async Task Stale_armed_identity_does_not_claim_fresh_replicas_fire()
    {
        await SeedAutomationAsync("a", WorkflowMode.Parallel);
        var stale = await StartReplicaAsync();
        await using (var db = NewDb())
        {
            var trigger = await db.AutomationTriggers.SingleAsync();
            trigger.Update("DeviceEvent", $$""" { "deviceId": "{{_deviceId}}", "eventType": "button.singleClick" } """);
            await db.SaveChangesAsync();
        }
        var fresh = await StartReplicaAsync();
        var press = Press();

        await stale.Feed.PublishAsync(press, CancellationToken.None);
        await stale.Dispatcher.WhenIdleAsync(CancellationToken.None);
        await fresh.Feed.PublishAsync(press, CancellationToken.None);
        await stale.Dispatcher.RunsFinishedAsync();
        await fresh.Dispatcher.RunsFinishedAsync();

        _ranNodes.Should().ContainSingle().Which.Should().Be("a");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var replica in _replicas)
        {
            await replica.Runner.StopFeedDrivenTriggersAsync();
            await replica.Dispatcher.StopAndDisposeAsync();
            replica.Engine.Dispose();
        }
    }

    private DeviceEventSnapshot Press() => new(
        _deviceId, "button.singleClick", new DeviceEventPayload(ButtonIndex: 1),
        DateTimeOffset.UtcNow,
        RawPayload: """{"action":"1_single","last_seen":"2026-09-23T10:00:00Z"}""");

    private ReeveDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(_store)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    private async Task SeedAutomationAsync(string nodeId, WorkflowMode mode) =>
        await SeedAutomationAsync(await SeedWorkflowAsync(nodeId, mode), triggers: 1);

    private async Task<Guid> SeedWorkflowAsync(string nodeId, WorkflowMode mode)
    {
        await using var db = NewDb();
        if (!await db.Users.AnyAsync(u => u.Id == _userId))
            db.Users.Add(new User(_userId, $"u_{_userId:N}", "Test", null, UserStatus.Active, false));

        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                new { id = nodeId, blockTypeId = "counting-block" }
            },
            edges = new[]
            {
                new { id = "c0", sourceNodeId = "__workflow_input__", targetNodeId = nodeId, mappings = Array.Empty<object>() }
            }
        });
        var workflow = SeededWorkflow.New(Guid.NewGuid(), $"Scope {nodeId}", null,
            definition, null, null, true, _userId, DateTimeOffset.UtcNow);
        workflow.ConfigureConcurrency(mode, maxConcurrentRuns: 4, maxQueuedRuns: 4,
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
        return workflow.Id;
    }

    private async Task SeedAutomationAsync(Guid workflowId, int triggers)
    {
        await using var db = NewDb();
        if (!await db.LogicalDevices.AnyAsync(device => device.Id == _deviceId))
            db.LogicalDevices.Add(new LogicalDevice(_deviceId, "Switch", "Test switch", null,
                new DeviceSource(Guid.NewGuid(), "test-switch", "Switch", null, DateTimeOffset.UtcNow), DateTimeOffset.UtcNow));
        var automation = new Automation(
            Guid.NewGuid(), "Press", null, workflowId, null,
            isEnabled: true, isDebugMode: false, createdByUserId: _userId, createdAtUtc: DateTimeOffset.UtcNow);
        db.Automations.Add(automation);
        for (var i = 0; i < triggers; i++)
        {
            db.AutomationTriggers.Add(new AutomationTrigger(
                Guid.NewGuid(), automation.Id, "DeviceEvent",
                $$"""{"deviceId":"{{_deviceId}}","eventType":"button.singleClick"}""",
                isEnabled: true, createdAtUtc: DateTimeOffset.UtcNow));
        }
        await db.SaveChangesAsync();
    }

    private async Task<Replica> StartReplicaAsync()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(_ =>
        {
            var provider = Substitute.For<IServiceProvider>();
            WorkflowContextForTests.ServedBy(provider, NewDb());
            provider.GetService(typeof(IWorkflowFireDedup)).Returns(_dedup);
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            return scope;
        });

        var counting = Substitute.For<IWorkflowBlockFactory>();
        counting.BlockTypeId.Returns("counting-block");
        counting.DisplayName.Returns("Counting");
        counting.Description.Returns("Counting");
        counting.Category.Returns("Test");
        counting.Inputs.Returns(Array.Empty<BlockPortDefinition>());
        counting.Outputs.Returns(Array.Empty<BlockPortDefinition>());
        counting.Create().Returns(_ => new NodeRecordingPlugin(_ranNodes));

        var engine = TestWorkflowEngine.Create(
            scopes,
            new WorkflowBlockRegistry([counting], [], true),
            NullLoggerFactory.Instance,
            TestDomainMetrics.Create(),
            Substitute.For<IWorkflowExecutionNotifier>(),
            Options.Create(new WorkflowOptions()),
            isMultiReplica: true,
            fireDedup: _dedup);

        var feed = new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance);
        var dispatcher = await TestTriggerRunDispatcher.StartedAsync();
        var runner = new TriggerSyncRunner(
            scopes,
            new TriggerPluginRegistry([new DeviceEventTriggerPluginFactory(feed)], []),
            engine,
            TestTriggerSync.Reloader(),
            new SafeModeState(false, null),
            NullLogger<TriggerSyncRunner>.Instance,
            dispatcher,
            TestWakeSource.Over(), TestTriggerSync.Gate(scopes),
            _dedup,
            Options.Create(new WorkflowOptions()), TimeProvider.System, new ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopes), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());
        await runner.RunCycleAsync(CancellationToken.None);

        var replica = new Replica(feed, dispatcher, runner, engine);
        _replicas.Add(replica);
        return replica;
    }

    private sealed record Replica(
        InfrastructureDeviceEventFeed Feed, TriggerRunDispatcher Dispatcher, TriggerSyncRunner Runner, WorkflowEngine Engine);

    private sealed class ClaimOnceFireDedup : IWorkflowFireDedup
    {
        private readonly ConcurrentDictionary<string, byte> _claimed = new(StringComparer.Ordinal);
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<bool> TryClaimFireAsync(string fireKey, TimeSpan window, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(_claimed.TryAdd(fireKey, 0));
        }

        public string Fingerprint(string fireKey) => WorkflowFireKey.Fingerprint(fireKey);
    }

    private sealed class NodeRecordingPlugin(ConcurrentBag<string> ranNodes) : IWorkflowBlockPlugin
    {
        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs,
            WorkflowBlockContext context,
            CancellationToken cancellationToken)
        {
            ranNodes.Add(context.NodeId!);
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
        }
    }
}
