using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Marks;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Automations.Matching;
using Reeve.Infrastructure.Workflows.Waking;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Tests.Automations.Fires;

internal sealed class AutomationFiresRig : IAsyncDisposable
{
    public static readonly DateTimeOffset Occurred = DateTimeOffset.Parse("2026-09-10T07:00:00Z");

    private readonly ServiceProvider _services;
    private readonly AutomationView _automations = new();
    private readonly CancellationTokenSource _applicationStopping = new();
    private readonly CountingMeterFactory _meters = new();
    private readonly DomainMetrics _metrics;
    private readonly MeterListener _listener = new();
    private readonly ConcurrentDictionary<string, long> _drops = new();

    public ConcurrentQueue<string> Steps { get; } = new();
    public FakeWaker Waker { get; }
    public FakeMarks Marks { get; }
    public FakeRunStarts Starts { get; }
    public RecordingOwnerView Owners { get; }
    public StartRefusals.RecordingLogger<AutomationFires> Log { get; } = new();
    public Guid WaitedForTrigger { get; } = Guid.NewGuid();
    public Guid WaitingRun { get; } = Guid.NewGuid();
    public AutomationFires Fires { get; }
    public bool DatabaseAway { get; set; }

    public AutomationFiresRig(WorkflowOptions? options = null)
    {
        var store = Guid.NewGuid().ToString();
        _services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options =>
            {
                if (DatabaseAway)
                    throw new InvalidOperationException("the database is away");
                options.UseInMemoryDatabase(store);
            })
            .AddWorkflowContextOver(store)
            .BuildServiceProvider();
        var scopes = _services.GetRequiredService<IServiceScopeFactory>();

        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Name == "reeve_trigger_runs_dropped_total" && _meters.Created.Contains(instrument.Meter))
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            _drops.AddOrUpdate((string)tags[0].Value!, value, (_, known) => known + value));
        _listener.Start();
        _metrics = new DomainMetrics(_meters);

        Marks = new FakeMarks(Steps);
        Starts = new FakeRunStarts(Steps);
        Owners = new RecordingOwnerView(Steps);
        var removedDevices = Substitute.For<IRemovedDeviceRunCheck>();
        removedDevices.StoppedForRemovedDeviceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Steps.Enqueue("gate");
            return false;
        });

        Waker = new FakeWaker(Steps, WaitedForTrigger, WaitingRun);

        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_applicationStopping.Token);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Occurred);

        Fires = new AutomationFires(
            Marks,
            new AutomationTriggerMatchGate(
                scopes, _automations, new TriggerStateConditionRegistry([]), removedDevices, Owners, NullLogger<AutomationTriggerMatchGate>.Instance),
            Waker,
            Starts,
            new DroppedPayloadKeyNotes(scopes, clock, NullLogger<DroppedPayloadKeyNotes>.Instance),
            _metrics,
            Options.Create(options ?? new WorkflowOptions()),
            lifetime,
            Log);
    }

    public long Drops(string reason) => _drops.GetValueOrDefault(reason);

    public void AnnounceStop() => _applicationStopping.Cancel();

    public async Task<AutomationFire> AutomationAsync(
        Guid? automationId = null, Guid? triggerId = null, bool enabled = true, bool alsoNeedsAnEvent = false)
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var id = automationId ?? Guid.NewGuid();
        var trigger = new AutomationTrigger(triggerId ?? Guid.NewGuid(), id, BuiltInTriggerTypes.StateChange, "{}", true, Occurred);
        db.Automations.Add(new Automation(
            id, "Hall light", null, Guid.NewGuid(), """{"Room":"hall"}""", enabled, false, Guid.NewGuid(), Occurred,
            folderId: null, triggerMatchMode: alsoNeedsAnEvent ? AutomationTriggerMatchMode.All : AutomationTriggerMatchMode.Any));
        db.AutomationTriggers.Add(trigger);
        if (alsoNeedsAnEvent)
            db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), id, BuiltInTriggerTypes.DeviceEvent, "{}", true, Occurred));
        await db.SaveChangesAsync();
        return new AutomationFire(id, trigger.Id, trigger.TriggerTypeId, trigger.ConfigurationJson, Occurred, null, null, null);
    }

    public async Task<Guid> WorkflowOfAsync(Guid automationId)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Automations
            .Where(automation => automation.Id == automationId).Select(automation => automation.WorkflowId).SingleAsync();
    }

    public async Task<Guid> OwnerOfAsync(Guid automationId)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Automations
            .Where(automation => automation.Id == automationId).Select(automation => automation.CreatedByUserId).SingleAsync();
    }

    public async Task ProjectAsync()
    {
        await using var scope = _services.CreateAsyncScope();
        var (automations, triggers) = await AutomationStateLoader.LoadAsync(
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), CancellationToken.None);
        _automations.State = AutomationState.Build(automations, triggers);
    }

    public async Task SwitchAsync(Guid automationId, bool enabled)
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.Automations.SingleAsync(automation => automation.Id == automationId)).SetEnabled(enabled, Occurred);
        await db.SaveChangesAsync();
    }

    public async Task<AutomationFire> ReconfigureAsync(AutomationFire fire, string configurationJson)
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.AutomationTriggers.SingleAsync(trigger => trigger.Id == fire.TriggerId))
            .Update(fire.TriggerTypeId, configurationJson);
        await db.SaveChangesAsync();
        return fire with { ConfigurationJson = configurationJson };
    }

    public async Task<IReadOnlyList<WorkflowExecutionLogEntry>> NotesAsync()
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionLogEntries.ToListAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Fires.Dispose();
        _listener.Dispose();
        _metrics.Dispose();
        _meters.Dispose();
        _applicationStopping.Dispose();
        await _services.DisposeAsync();
    }

    internal sealed class FakeMarks(ConcurrentQueue<string> steps) : ITriggerMarks
    {
        public bool IntervalIsFree { get; set; } = true;

        public ConcurrentQueue<(Guid TriggerId, string Subject, TimeSpan Interval)> Asked { get; } = new();

        public Task<bool> TryAdvanceAsync(Guid triggerId, DateTimeOffset handledUpToUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> TryTakeIntervalAsync(Guid triggerId, string subject, TimeSpan interval, CancellationToken cancellationToken)
        {
            steps.Enqueue("interval");
            Asked.Enqueue((triggerId, subject, interval));
            return Task.FromResult(IntervalIsFree);
        }
    }

    internal sealed class FakeRunStarts(ConcurrentQueue<string> steps) : IAutomationRunStarts
    {
        public AutomationFireResult Answer { get; set; } = AutomationFireResult.Started;

        public Exception? Failure { get; set; }

        public ConcurrentQueue<AutomationRunStart> Asked { get; } = new();

        public ConcurrentDictionary<Guid, TaskCompletionSource> Held { get; } = new();

        public async Task<AutomationFireResult> StartAsync(AutomationRunStart start, CancellationToken cancellationToken)
        {
            steps.Enqueue("start");
            Asked.Enqueue(start);
            if (Held.TryGetValue(start.AutomationId, out var held))
                await held.Task.WaitAsync(cancellationToken);
            return Failure is { } failure ? throw failure : Answer;
        }
    }

    internal sealed class FakeWaker(ConcurrentQueue<string> steps, Guid waitedForTrigger, Guid waitingRun) : IWorkflowRunWaker
    {
        public Exception? Failure { get; set; }

        public ConcurrentQueue<(Guid RunId, IReadOnlyDictionary<string, object?>? Payload)> Wakes { get; } = new();

        public Task<IReadOnlyList<Guid>> FireAsync(
            Guid triggerId,
            Func<IReadOnlyDictionary<string, object?>?> payload,
            Func<bool> shouldWake,
            CancellationToken cancellationToken)
        {
            if (Failure is { } failure)
                throw failure;
            if (triggerId != waitedForTrigger || !shouldWake())
                return Task.FromResult<IReadOnlyList<Guid>>([]);

            steps.Enqueue("wake");
            Wakes.Enqueue((waitingRun, payload()));
            return Task.FromResult<IReadOnlyList<Guid>>([waitingRun]);
        }

        public Task<int> ReportAsync(
            Guid deviceId,
            IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state,
            IReadOnlyList<WaitingRun> waitingRuns,
            IWorkflowOwnerDeviceView ownerDeviceView,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    internal sealed class RecordingOwnerView(ConcurrentQueue<string> steps) : IWorkflowOwnerDeviceView
    {
        private readonly HidingOwnerDeviceView _inner = new();

        public void Hide(Guid ownerId, Guid deviceId) => _inner.Hide(ownerId, deviceId);

        public void Show(Guid ownerId, Guid deviceId) => _inner.Show(ownerId, deviceId);

        public void FailLookup(Guid ownerId, Guid deviceId) => _inner.FailLookup(ownerId, deviceId);

        public Task<OwnerDeviceAnswer> OwnerMayViewAsync(Guid ownerId, Guid deviceId)
        {
            steps.Enqueue("owner");
            return _inner.OwnerMayViewAsync(ownerId, deviceId);
        }

        public Task<IReadOnlySet<Guid>> DevicesOwnerMayViewAsync(
            Guid ownerId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken) =>
            _inner.DevicesOwnerMayViewAsync(ownerId, deviceIds, cancellationToken);

        public Task<IReadOnlySet<Guid>> OwnersWhoMayViewAsync(
            IReadOnlyCollection<Guid> ownerIds, Guid deviceId, CancellationToken cancellationToken) =>
            _inner.OwnersWhoMayViewAsync(ownerIds, deviceId, cancellationToken);
    }

    private sealed class CountingMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _created = [];

        public IReadOnlyList<Meter> Created => _created;

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            _created.Add(meter);
            return meter;
        }

        public void Dispose() => _created.ForEach(meter => meter.Dispose());
    }
}
