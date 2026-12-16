using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Bootstrap;
using Reeve.Application.Workflows;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Plugins.Repairs;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations;

internal sealed class TriggerStartHarness : IAsyncDisposable
{
    private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(30);
    private readonly ReeveDbContext _db;
    private readonly List<ParkedTriggerPlugin> _plugins = [];
    private readonly Factory _factory;
    private readonly IServiceScopeFactory _scopes;
    private readonly IWorkflowEngine _engine = Substitute.For<IWorkflowEngine>();
    private bool _dispatcherStarted;
    public TriggerSyncRunner Runner { get; }
    public IWorkflowEngine Engine => _engine;
    public TriggerRunDispatcher Dispatcher { get; } = TestTriggerRunDispatcher.Unstarted();
    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.Parse("2026-10-23T00:00:00Z"));
    public TimerSignalingTimeProvider TimeProvider { get; }
    public List<Guid> TriggerIds { get; }
    public Guid AutomationId { get; }
    public int FactoryCreateCalls { get; private set; }
    public InMemoryAlertStore Alerts { get; } = new();

    public List<AlertRecord> OpenAlerts() =>
        Alerts.Rows.Where(row => row.Kind == TriggerArmAlerts.Kind && row.State == AlertState.Open).ToList();

    private TriggerStartHarness(ReeveDbContext db, List<Guid> triggerIds, Guid automationId, ILogger<TriggerSyncRunner> runnerLogger)
    {
        _db = db;
        TriggerIds = triggerIds;
        AutomationId = automationId;
        TimeProvider = new TimerSignalingTimeProvider(Clock);
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(ReeveDbContext)).Returns(db);
        provider.GetService(typeof(TriggerArmAlerts)).Returns(_ => Reconciler());
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        _scopes = Substitute.For<IServiceScopeFactory>();
        _scopes.CreateScope().Returns(scope);
        _factory = new Factory(this);
        Runner = new TriggerSyncRunner(_scopes, new TriggerPluginRegistry([_factory], []),
            _engine, TestTriggerSync.Reloader(), new SafeModeState(false, null),
            runnerLogger, Dispatcher, TestWakeSource.Over(),
            TestTriggerSync.Gate(_scopes), TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider, new ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(_scopes), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());
    }

    private TriggerArmAlerts Reconciler()
    {
        var facts = Substitute.For<ITriggerArmAlertFacts>();
        facts.ReadAutomationNamesAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, string> { [AutomationId] = "automation" });
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => Clock.GetUtcNow());
        return new TriggerArmAlerts(facts, Alerts, Alerts, clock, NullLogger<TriggerArmAlerts>.Instance);
    }

    public Task WaitForStartTimerAsync() => TimeProvider.WaitForTimerAsync(WaitBound);

    public static async Task<TriggerStartHarness> CreateAsync(int count, ILogger<TriggerSyncRunner>? runnerLogger = null)
    {
        var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var automation = new Automation(Guid.NewGuid(), "automation", null, Guid.NewGuid(), null,
            true, false, owner, now);
        db.Automations.Add(automation);
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids)
            db.AutomationTriggers.Add(new AutomationTrigger(id, automation.Id, "Parked", "{}", true, now));
        await db.SaveChangesAsync();
        var harness = new TriggerStartHarness(db, ids, automation.Id, runnerLogger ?? NullLogger<TriggerSyncRunner>.Instance);
        foreach (var _ in ids) harness.AddPlugin();
        return harness;
    }

    public ParkedTriggerPlugin Plugin(int index) => _plugins[index];
    public ParkedTriggerPlugin AddPlugin()
    {
        var plugin = new ParkedTriggerPlugin();
        _plugins.Add(plugin);
        return plugin;
    }

    public async Task RemoveTriggerAsync(int index)
    {
        _db.AutomationTriggers.Remove(await _db.AutomationTriggers.FindAsync(TriggerIds[index])
            ?? throw new InvalidOperationException("trigger missing"));
        await _db.SaveChangesAsync();
    }

    public async Task AddTriggerAsync()
    {
        var id = Guid.NewGuid();
        _db.AutomationTriggers.Add(new AutomationTrigger(id, AutomationId, "Parked", "{}", true,
            DateTimeOffset.UtcNow));
        TriggerIds.Add(id);
        await _db.SaveChangesAsync();
        AddPlugin();
    }

    public async Task ReAddTriggerAsync(int index, string configurationJson)
    {
        _db.AutomationTriggers.Add(new AutomationTrigger(TriggerIds[index], AutomationId, "Parked",
            configurationJson, true, DateTimeOffset.UtcNow));
        await _db.SaveChangesAsync();
    }

    public async Task StartDispatcherAsync()
    {
        await Dispatcher.StartAsync(CancellationToken.None);
        _dispatcherStarted = true;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var plugin in _plugins)
        {
            plugin.SynchronousStartGate?.Set();
            plugin.Finish();
        }
        await Runner.StopLeaderOwnedTriggersAsync();
        await Runner.StopFeedDrivenTriggersAsync();
        foreach (var plugin in _plugins.Where(plugin => plugin.WasCreated))
            await plugin.Disposed.Task.WaitAsync(WaitBound);
        if (_dispatcherStarted)
            await Dispatcher.StopAndDisposeAsync();
        else
            Dispatcher.Dispose();
        await _db.DisposeAsync();
    }

    private sealed class Factory(TriggerStartHarness harness) : ITriggerPluginFactory
    {
        public string TriggerTypeId => "Parked";
        public string DisplayName => TriggerTypeId;
        public string Description => TriggerTypeId;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config)
        {
            harness.FactoryCreateCalls++;
            return (harness._plugins.FirstOrDefault(plugin => !plugin.WasCreated) ?? harness.AddPlugin())
                .MarkCreated();
        }
    }
}

internal sealed class TimerSignalingTimeProvider(FakeTimeProvider inner) : TimeProvider
{
    private readonly SemaphoreSlim _created = new(0);

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
    public override long GetTimestamp() => inner.GetTimestamp();
    public override long TimestampFrequency => inner.TimestampFrequency;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = inner.CreateTimer(callback, state, dueTime, period);
        _created.Release();
        return timer;
    }

    public Task WaitForTimerAsync(TimeSpan timeout) => _created.WaitAsync(timeout);
}

internal sealed class ParkedTriggerPlugin : ITriggerPlugin, ILosableTrigger
{
    public bool IsLost { get; set; }
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource TokenCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource? StopCompletion { get; set; }
    public bool WasCreated { get; private set; }
    public bool DisposedWhileStarting { get; private set; }
    public ManualResetEventSlim? SynchronousStartGate { get; set; }
    public TriggerContext? Context { get; private set; }
    public int StartCalls { get; private set; }
    public int StopCalls { get; private set; }
    public int DisposeCalls { get; private set; }
    public CancellationToken Token { get; private set; }
    public ITriggerPlugin MarkCreated() { WasCreated = true; return this; }
    public async Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        StartCalls++;
        Token = cancellationToken;
        cancellationToken.Register(() => TokenCancelled.TrySetResult());
        Context = context;
        Entered.TrySetResult();
        SynchronousStartGate?.Wait(TestContext.Current.CancellationToken);
        await _completion.Task;
    }
    public void Finish() => _completion.TrySetResult();
    public void Fail(Exception exception) => _completion.TrySetException(exception);
    public CancellationToken StopToken { get; private set; }
    public Task StopAsync(CancellationToken cancellationToken)
    {
        StopToken = cancellationToken;
        StopCalls++;
        StopEntered.TrySetResult();
        return StopCompletion?.Task ?? Task.CompletedTask;
    }
    public ValueTask DisposeAsync()
    {
        DisposeCalls++;
        DisposedWhileStarting = !_completion.Task.IsCompleted;
        Disposed.TrySetResult();
        return ValueTask.CompletedTask;
    }
}
