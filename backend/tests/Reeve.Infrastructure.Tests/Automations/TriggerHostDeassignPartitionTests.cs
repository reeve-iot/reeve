using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Application.Workflows;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerHostDeassignPartitionTests
{
    [Fact]
    public async Task Deassigning_the_trigger_host_lease_stops_leader_owned_triggers_but_leaves_feed_driven_ones_running()
    {
        await using var harness = await TriggerHarness.CreateAsync();

        await harness.Runner.RunCycleAsync(CancellationToken.None);
        harness.CronPlugin.IsRunning.Should().BeTrue("precondition: the leader-owned Cron trigger is armed");
        harness.StateChangePlugin.IsRunning.Should().BeTrue("precondition: the feed-driven StateChange trigger is armed");

        var ownedUnit = new TriggerHostOwnedUnit(harness.Runner);
        await ownedUnit.StartAsync(CancellationToken.None);
        await ownedUnit.StopAsync(CancellationToken.None);

        harness.CronPlugin.IsRunning.Should().BeFalse(
            "the leader-owned Cron trigger belongs to the lease and must stop when the lease is lost");
        harness.StateChangePlugin.IsRunning.Should().BeTrue(
            "the feed-driven StateChange trigger was armed by FeedDrivenTriggerHostedService independently of " +
            "ownership; this replica still ingests device state on an in-process feed no peer can hear, so " +
            "stopping it here silently drops automations for up to a full 30 s re-arm tick");
    }

    [Fact]
    public async Task Losing_the_tenure_through_the_unit_host_disarms_leader_owned_triggers_only()
    {
        await using var harness = await TriggerHarness.CreateAsync();
        var host = new ReeveUnit<TriggerHostOwnedUnit>(
            new TriggerHostOwnedUnit(harness.Runner), new HeldUnitKinds(), TimeProvider.System, NullLogger<ReeveUnit<TriggerHostOwnedUnit>>.Instance);
        var context = new TestOwnedContext(TriggerHostOwnedUnit.Key);
        using var stop = new CancellationTokenSource();

        var run = host.OnAcquiredAsync(context, stop.Token);
        await Spin.UntilAsync(() => harness.CronPlugin.IsRunning && harness.StateChangePlugin.IsRunning);

        await stop.CancelAsync();
        await host.OnLostAsync(context);
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        harness.CronPlugin.IsRunning.Should().BeFalse("a trigger left armed here would fire beside the new owner's");
        harness.StateChangePlugin.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task Feed_driven_shutdown_stop_leaves_leader_owned_triggers_running()
    {
        await using var harness = await TriggerHarness.CreateAsync();

        await harness.Runner.RunCycleAsync(CancellationToken.None);

        await harness.Runner.StopFeedDrivenTriggersAsync();

        harness.StateChangePlugin.IsRunning.Should().BeFalse();
        harness.CronPlugin.IsRunning.Should().BeTrue(
            "the feed-driven service must never stop triggers owned by TriggerHostOwnedUnit");
    }

    [Fact]
    public async Task The_two_narrow_stops_together_cover_every_active_trigger()
    {
        await using var harness = await TriggerHarness.CreateAsync();

        await harness.Runner.RunCycleAsync(CancellationToken.None);

        await harness.Runner.StopLeaderOwnedTriggersAsync();
        await harness.Runner.StopFeedDrivenTriggersAsync();

        harness.CronPlugin.IsRunning.Should().BeFalse();
        harness.StateChangePlugin.IsRunning.Should().BeFalse();
    }

    private sealed class TriggerHarness : IAsyncDisposable
    {
        public required ReeveDbContext Db { get; init; }
        public required TriggerSyncRunner Runner { get; init; }
        public required RecordingTriggerPlugin CronPlugin { get; init; }
        public required RecordingTriggerPlugin StateChangePlugin { get; init; }

        public static async Task<TriggerHarness> CreateAsync()
        {
            var options = new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase($"trigger-deassign-{Guid.NewGuid():N}")
                .Options;
            var db = new ReeveDbContext(options);

            var userId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;

            var automation = new Automation(
                Guid.NewGuid(), "auto", null, Guid.NewGuid(), null,
                isEnabled: true, isDebugMode: false, createdByUserId: userId, createdAtUtc: now);
            db.Automations.Add(automation);
            db.AutomationTriggers.Add(new AutomationTrigger(
                Guid.NewGuid(), automation.Id, "Cron", "{}", isEnabled: true, createdAtUtc: now));
            db.AutomationTriggers.Add(new AutomationTrigger(
                Guid.NewGuid(), automation.Id, "StateChange", "{}", isEnabled: true, createdAtUtc: now));
            await db.SaveChangesAsync();

            var cronFactory = new RecordingTriggerFactory("Cron");
            var stateChangeFactory = new RecordingTriggerFactory("StateChange");
            var registry = new TriggerPluginRegistry([cronFactory, stateChangeFactory], []);

            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(ReeveDbContext)).Returns(db);
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            var scopeFactory = Substitute.For<IServiceScopeFactory>();
            scopeFactory.CreateScope().Returns(scope);

            var runner = new TriggerSyncRunner(
                scopeFactory,
                registry,
                Substitute.For<IWorkflowEngine>(),
                TestTriggerSync.Reloader(),
                new SafeModeState(false, null),
                NullLogger<TriggerSyncRunner>.Instance, TestTriggerRunDispatcher.Unstarted(),
                TestWakeSource.Over(), TestTriggerSync.Gate(scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

            return new TriggerHarness
            {
                Db = db,
                Runner = runner,
                CronPlugin = cronFactory.Instance,
                StateChangePlugin = stateChangeFactory.Instance,
            };
        }

        public async ValueTask DisposeAsync() => await Db.DisposeAsync();
    }

    private sealed class RecordingTriggerFactory(string triggerTypeId) : ITriggerPluginFactory
    {
        public RecordingTriggerPlugin Instance { get; } = new();

        public string TriggerTypeId { get; } = triggerTypeId;
        public string DisplayName => TriggerTypeId;
        public string Description => TriggerTypeId;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => Instance;
    }

    private sealed class RecordingTriggerPlugin : ITriggerPlugin
    {
        public bool IsRunning { get; private set; }

        public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
        {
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
