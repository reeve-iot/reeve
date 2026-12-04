using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.Infrastructure.Tests.Plugins.Repairs;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed record StartedRun(Guid WorkflowId, WorkflowFire? Fire);

internal sealed record SeededTrigger(Guid AutomationId, Guid TriggerId, Guid WorkflowId);

internal sealed class PooledLiveParts : IAsyncDisposable
{
    public const string FiringTriggerTypeId = "pool-fixture.firing-trigger";
    public const string GatedStartTriggerTypeId = "pool-fixture.gated-start-trigger";
    public const string DescribedTriggerTypeId = "pool-fixture.described-trigger";
    public const string BehaviorSubscriber = "PluginForPool.PoolSubscriberBehaviorAlertSubscriber";

    public static readonly TimeSpan Guard = PoolHostContainer.Guard;

    private static readonly TimeSpan Backstop = TimeSpan.FromHours(1);

    private readonly PoolHostContainer container;
    private readonly Lock gate = new();
    private readonly List<StartedRun> runs = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];
    private readonly CancellationTokenSource loopStop = new();
    private Task? loop;

    public PooledLiveParts(PoolHostContainer container)
    {
        this.container = container;
        Reloader = container.Services.GetRequiredService<AutomationTriggerReloader>();
        TriggerServices = container.Services.GetRequiredService<PooledTriggerServices>();
        StartTime = new TimerSignalingTimeProvider(Clock);
    }

    public TriggerPluginRegistry TriggerRegistry { get; } = new([], []);

    public AutomationTriggerReloader Reloader { get; }

    public PooledTriggerServices TriggerServices { get; }

    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.Parse("2026-10-23T00:00:00Z"));

    public TimerSignalingTimeProvider StartTime { get; }

    public InMemoryAlertStore Alerts { get; } = new();

    public IWorkflowEngine Engine { get; } = Substitute.For<IWorkflowEngine>();

    public SystemAlertBus Bus { get; private set; } = null!;

    public TriggerRunDispatcher Dispatcher { get; private set; } = null!;

    public TriggerSyncRunner Runner { get; private set; } = null!;

    public IReadOnlyList<StartedRun> Runs
    {
        get
        {
            lock (gate)
            {
                return [.. runs];
            }
        }
    }

    public IReadOnlyList<string> OpenArmAlerts =>
        [.. Alerts.Rows.Where(row => row.Kind == TriggerArmAlerts.Kind && row.State == Reeve.Domain.Alerts.AlertState.Open).Select(row => row.Kind)];

    public void Register(IServiceCollection services)
    {
        var facts = Substitute.For<ITriggerArmAlertFacts>();
        facts.ReadAutomationNamesAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<Guid>>().ToDictionary(id => id, _ => "automation"));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => Clock.GetUtcNow());
        services.AddSingleton<IAlertRegistry>(Alerts);
        services.AddSingleton<IAlertLookup>(Alerts);
        services.AddSingleton<IOpenAlertReader>(Alerts);
        services.AddSingleton(clock);
        services.AddSingleton(sp => new TriggerArmAlerts(
            facts, Alerts, Alerts, clock, sp.GetRequiredService<ILoggerFactory>().CreateLogger<TriggerArmAlerts>()));
    }

    public void AttachBus(IServiceProvider provider)
    {
        var loggers = container.Services.GetRequiredService<ILoggerFactory>();
        var loadResult = new PluginLoadResult(
            PluginBootFactories.None, new DiscoveryMatcherIndex([]), [], [], [], new HashSet<string>());
        Bus = new SystemAlertBus(
            [], loggers.CreateLogger<SystemAlertBus>(), loadResult, provider, null,
            container.Services.GetRequiredService<PooledAlertSubscribers>());
    }

    public async Task StartRunnerAsync(IServiceProvider provider)
    {
        var loggers = container.Services.GetRequiredService<ILoggerFactory>();
        Engine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(),
                cancellationToken: Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                Record(new StartedRun(call.Arg<Guid>(), call.ArgAt<WorkflowFire?>(1)));
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
            });
        Dispatcher = await TestTriggerRunDispatcher.StartedAsync();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        Runner = new TriggerSyncRunner(
            scopes, TriggerRegistry, Engine, Reloader, new SafeModeState(false, null),
            loggers.CreateLogger<TriggerSyncRunner>(), Dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(scopes),
            TestTriggerSync.PermissiveFireDedup(), Options.Create(new WorkflowOptions()), StartTime, new ReplicaEligibility(),
            PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopes), TestTriggerSync.Serving());
    }

    public Task SyncAsync() => Runner.RunCycleAsync(CancellationToken.None).WaitAsync(Guard);

    public void StartSyncLoop() =>
        loop ??= Task.Run(() => Runner.RunSyncLoopAsync(true, Backstop, loopStop.Token));

    public Task ReconcileAlertsAsync() => Runner.ReconcileArmAlertsAsync(CancellationToken.None).WaitAsync(Guard);

    public Task WaitForRunsAsync(int count)
    {
        lock (gate)
        {
            if (runs.Count >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((count, signal));
            return signal.Task.WaitAsync(Guard);
        }
    }

    public Task RunsFinishedAsync() => Dispatcher.RunsFinishedAsync();

    public async ValueTask DisposeAsync()
    {
        var failures = new List<Exception>();
        await loopStop.CancelAsync();
        if (loop is not null)
        {
            await TearDownAsync("the sync loop", loop, failures);
        }

        if (Runner is not null)
        {
            await TearDownAsync("the runner's stop", Task.WhenAll(Runner.StopLeaderOwnedTriggersAsync(), Runner.StopFeedDrivenTriggersAsync()), failures);
        }

        if (Dispatcher is not null)
        {
            await TearDownAsync("the dispatcher", Dispatcher.StopAndDisposeAsync(), failures);
        }

        if (Bus is not null)
        {
            await TearDownAsync("the alert bus", Bus.DisposeAsync().AsTask(), failures);
        }

        loopStop.Dispose();
        if (failures.Count > 0)
        {
            throw new AggregateException("The live parts did not tear down cleanly.", failures);
        }
    }

    public static string ConfigurationJson(params (string Name, string Value)[] config) =>
        JsonSerializer.Serialize(config.ToDictionary(item => item.Name, item => item.Value));

    private static async Task TearDownAsync(string step, Task work, List<Exception> failures)
    {
        try
        {
            await work.WaitAsync(Guard);
        }
        catch (TimeoutException)
        {
            failures.Add(new TimeoutException($"Tearing down {step} outlasted {Guard.TotalSeconds:0} s."));
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }
    }

    private void Record(StartedRun run)
    {
        lock (gate)
        {
            runs.Add(run);
            foreach (var entry in waiting.Where(entry => runs.Count >= entry.Count).ToList())
            {
                waiting.Remove(entry);
                entry.Signal.TrySetResult();
            }
        }
    }
}
