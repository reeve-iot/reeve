using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Tests.Plugins.Repairs;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations;

internal sealed class TriggerLaneRig
{
    public const string PooledTypeId = "acme.pooled-trigger";
    public const string UnregisteredPooledTypeId = "acme.withdrawn-trigger";
    public const string PooledOwnerId = "acme.pooled";
    public const string LeaderTypeId = "Pulse";
    public const string FeedTypeId = "StateChange";
    public const string PoolId = "side";

    private readonly FixedSource source = new();
    private readonly string poolId;

    public TriggerLaneRig(
        bool clustered = true,
        ILogger<TriggerSyncRunner>? runnerLog = null,
        InMemoryAlertStore? alerts = null,
        string poolId = PoolId)
    {
        this.poolId = poolId;
        Assignments.Assign(PooledOwnerId, poolId);
        Factories = new Dictionary<string, CountingTriggerFactory>(StringComparer.OrdinalIgnoreCase)
        {
            [PooledTypeId] = new(PooledTypeId),
            [LeaderTypeId] = new(LeaderTypeId),
            [FeedTypeId] = new(FeedTypeId),
        };
        var scopeFactory = alerts is null ? Substitute.For<IServiceScopeFactory>() : ScopesOver(alerts);
        Runner = new TriggerSyncRunner(
            scopeFactory, new TriggerPluginRegistry([.. Factories.Values], []),
            Substitute.For<IWorkflowEngine>(), Reloader, new SafeModeState(false, null),
            runnerLog ?? NullLogger<TriggerSyncRunner>.Instance, TestTriggerRunDispatcher.Unstarted(),
            TestWakeSource.Over(), TestTriggerSync.Gate(scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), Time, new ReplicaEligibility(),
            PermissivePluginGenerationGuard.Instance, source, TestTriggerSync.Serving(),
            TestTriggerSync.Lanes(Rule, Assignments, DeclaredOwnerOf, clustered), TestTriggerSync.HereStarts());
    }

    public FixedPoolHostRule Rule { get; } = FixedPoolHostRule.Never();

    public FixedPoolAssignments Assignments { get; } = new();

    public AutomationTriggerReloader Reloader { get; } = TestTriggerSync.Reloader();

    public FakeTimeProvider Time { get; } = new(DateTimeOffset.Parse("2026-10-23T00:00:00Z"));

    public IReadOnlyDictionary<string, CountingTriggerFactory> Factories { get; }

    public TriggerSyncRunner Runner { get; }

    public CountingTriggerFactory Pooled => Factories[PooledTypeId];

    public CountingTriggerFactory Leader => Factories[LeaderTypeId];

    public CountingTriggerFactory Feed => Factories[FeedTypeId];

    public bool DevicesExist
    {
        set => source.DevicesExist = value;
    }

    public TriggerSyncRow Add(string triggerTypeId, Guid? automationId = null, string configurationJson = "{}")
    {
        var row = new TriggerSyncRow(
            Guid.NewGuid(), automationId ?? Guid.NewGuid(), triggerTypeId, configurationJson, Guid.NewGuid(), null, false, Guid.NewGuid());
        source.Rows.Add(row);
        return row;
    }

    public void Remove(TriggerSyncRow row) => source.Rows.Remove(row);

    public void PoolBecomesSingleCopyHostedHere()
    {
        Rule.SingleCopyHeldHere(poolId);
        Rule.HostedHere(poolId);
    }

    public void PoolBecomesSingleCopyHostedElsewhere()
    {
        Rule.SingleCopyHeldHere(poolId);
        Rule.HostedElsewhere(poolId);
    }

    public Task PassAsync(TriggerLoop loop) => Runner.RunCycleAsync(CancellationToken.None, loop).WaitAsync(TimeSpan.FromSeconds(10));

    public async Task PassesAsync(int count, params TriggerLoop[] order)
    {
        for (var pass = 0; pass < count; pass++)
        {
            foreach (var loop in order)
            {
                await PassAsync(loop);
            }
        }
    }

    public void AgeFailures() => Time.Advance(TriggerSyncRunner.ArmAlertMinimumAge);

    public Task ReconcileLeaderAlertsAsync() =>
        Runner.ReconcileArmAlertsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

    public Task ReconcileHostAlertsAsync() =>
        Runner.ReconcileHostArmAlertsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

    private IServiceScopeFactory ScopesOver(InMemoryAlertStore alerts)
    {
        var facts = Substitute.For<ITriggerArmAlertFacts>();
        facts.ReadAutomationNamesAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<Guid>>().ToDictionary(id => id, _ => "Porch light"));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => Time.GetUtcNow());
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(TriggerArmAlerts)).Returns(_ =>
            new TriggerArmAlerts(facts, alerts, alerts, clock, NullLogger<TriggerArmAlerts>.Instance));
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);
        return scopeFactory;
    }

    private static string? DeclaredOwnerOf(string triggerTypeId) =>
        string.Equals(triggerTypeId, PooledTypeId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(triggerTypeId, UnregisteredPooledTypeId, StringComparison.OrdinalIgnoreCase)
            ? PooledOwnerId
            : null;

    private sealed class FixedSource : ITriggerSyncSource
    {
        public List<TriggerSyncRow> Rows { get; } = [];

        public bool DevicesExist { get; set; } = true;

        public Task<TriggerSyncInput?> TryReadAsync(CancellationToken cancellationToken)
        {
            var devicesExist = DevicesExist;
            return Task.FromResult<TriggerSyncInput?>(new TriggerSyncInput([.. Rows], _ => devicesExist));
        }

        public Task WaitUntilServingAsync(TimeSpan bound, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

internal sealed class CountingTriggerFactory(string triggerTypeId) : ITriggerPluginFactory
{
    private readonly TaskCompletionSource firstStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int created;
    private int started;
    private int stopped;

    public Exception? FailStartWith { get; set; }

    public int Created => Volatile.Read(ref created);

    public int Started => Volatile.Read(ref started);

    public int Stopped => Volatile.Read(ref stopped);

    public Task WhenStartedAsync() => firstStart.Task.WaitAsync(TimeSpan.FromSeconds(10));

    public string TriggerTypeId { get; } = triggerTypeId;

    public string DisplayName => TriggerTypeId;

    public string Description => TriggerTypeId;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config)
    {
        Interlocked.Increment(ref created);
        return new Plugin(this);
    }

    private sealed class Plugin(CountingTriggerFactory owner) : ITriggerPlugin
    {
        public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
        {
            if (owner.FailStartWith is { } failure)
            {
                return Task.FromException(failure);
            }

            Interlocked.Increment(ref owner.started);
            owner.firstStart.TrySetResult();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref owner.stopped);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
