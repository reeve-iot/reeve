using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Workflows;
using Reeve.Cluster;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Placement;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Tests.Shared;

internal static class TestTriggerSync
{
    public static AutomationTriggerReloader Reloader() => new();

    public static TriggerLanes Lanes(
        IPoolHostRule? rule = null,
        IPoolAssignments? assignments = null,
        Func<string, string?>? declaredTriggerOwnerOf = null,
        bool clustered = false) =>
        new(new FixedCoordination(clustered), rule ?? FixedPoolHostRule.Never(), assignments ?? new FixedPoolAssignments(),
            declaredTriggerOwnerOf ?? (_ => null));

    public static FireStartForwarding HereStarts() =>
        new(new RunsHere(), Substitute.For<IOwnerRouter>(), NullLogger<FireStartForwarding>.Instance);

    private sealed class RunsHere : IWorkflowRunPlacement
    {
        public Task<WorkflowRunPlacement> ForWorkflowAsync(Guid workflowId, CancellationToken cancellationToken) =>
            Task.FromResult(WorkflowRunPlacement.Here);

        public bool HostsAll(IReadOnlyList<string> pools) => false;
    }

    private sealed class FixedCoordination(bool clustered) : IOwnershipCoordinationMode
    {
        public bool IsClustered { get; } = clustered;
    }

    public static AutomationTriggerMatchGate Gate(IServiceScopeFactory scopeFactory, IWorkflowOwnerDeviceView? ownerDeviceView = null) =>
        new(scopeFactory, new TriggerStateConditionRegistry([]), NoRemovedDevices, ownerDeviceView ?? EveryDeviceVisible,
            NullLogger<AutomationTriggerMatchGate>.Instance);

    public static IRemovedDeviceRunCheck NoRemovedDevices { get; } = new NoRemovedDeviceCheck();

    public static IWorkflowOwnerDeviceView EveryDeviceVisible { get; } = new HidingOwnerDeviceView();

    public static IWorkflowFireDedup PermissiveFireDedup() => new AlwaysNewFireDedup();

    public static ITriggerSyncSource DatabaseSource(IServiceScopeFactory scopeFactory) => new DatabaseTriggerSource(scopeFactory);

    public static ITriggerSyncSource FixedSource(params TriggerSyncRow[] rows) => new FixedTriggerSource(rows);

    private sealed class FixedTriggerSource(TriggerSyncRow[] rows) : ITriggerSyncSource
    {
        public Task<TriggerSyncInput?> TryReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<TriggerSyncInput?>(new TriggerSyncInput(rows, _ => false));

        public Task WaitUntilServingAsync(TimeSpan bound, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class DatabaseTriggerSource(IServiceScopeFactory scopeFactory) : ITriggerSyncSource
    {
        public async Task<TriggerSyncInput?> TryReadAsync(CancellationToken cancellationToken)
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var rows = await db.AutomationTriggers
                .AsNoTracking()
                .Where(t => t.IsEnabled && t.Automation.IsEnabled)
                .Select(t => new TriggerSyncRow(
                    t.Id, t.AutomationId, t.TriggerTypeId, t.ConfigurationJson,
                    t.Automation.WorkflowId, t.Automation.InputParametersJson, t.Automation.IsDebugMode,
                    t.Automation.CreatedByUserId))
                .ToListAsync(cancellationToken);
            var devices = (await db.LogicalDevices.AsNoTracking().Select(d => d.Id).ToListAsync(cancellationToken)).ToHashSet();
            return new TriggerSyncInput(rows, devices.Contains);
        }

        public Task WaitUntilServingAsync(TimeSpan bound, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public static SettablePhase Serving() => new();

    internal sealed class SettablePhase : IReplicaPhase
    {
        public ReplicaPhase Current { get; set; } = ReplicaPhase.Serving;

        public Task<ReplicaPhase> WaitForChangeAsync(ReplicaPhase seen, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

        private sealed class AlwaysNewFireDedup : IWorkflowFireDedup
    {
        public Task<bool> TryClaimFireAsync(string fireKey, TimeSpan window, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public string Fingerprint(string fireKey) => "test";
    }

    private sealed class NoRemovedDeviceCheck : IRemovedDeviceRunCheck
    {
        public Task<bool> StoppedForRemovedDeviceAsync(Guid automationId, CancellationToken cancellationToken) => Task.FromResult(false);
    }
}

internal sealed class HidingOwnerDeviceView : IWorkflowOwnerDeviceView
{
    private readonly HashSet<(Guid WorkflowId, Guid DeviceId)> _hiddenFromWorkflows = [];
    private readonly HashSet<(Guid WorkflowId, Guid DeviceId)> _unreadable = [];
    private readonly HashSet<Guid> _runsThatLostView = [];

    public void Hide(Guid workflowId, Guid deviceId)
    {
        lock (_hiddenFromWorkflows) _hiddenFromWorkflows.Add((workflowId, deviceId));
    }

    public void FailLookup(Guid workflowId, Guid deviceId)
    {
        lock (_hiddenFromWorkflows) _unreadable.Add((workflowId, deviceId));
    }

    public void Show(Guid workflowId, Guid deviceId)
    {
        lock (_hiddenFromWorkflows)
        {
            _hiddenFromWorkflows.Remove((workflowId, deviceId));
            _unreadable.Remove((workflowId, deviceId));
        }
    }

    public void LoseView(Guid executionLogId)
    {
        lock (_runsThatLostView) _runsThatLostView.Add(executionLogId);
    }

    public Task<OwnerDeviceAnswer> OwnerMayViewAsync(Guid workflowId, Guid deviceId)
    {
        lock (_hiddenFromWorkflows)
            return Task.FromResult(
                _unreadable.Contains((workflowId, deviceId)) ? OwnerDeviceAnswer.Unknown
                : _hiddenFromWorkflows.Contains((workflowId, deviceId)) ? OwnerDeviceAnswer.MayNotView
                : OwnerDeviceAnswer.MayView);
    }

    public bool DeviceSetLookupThrows { get; set; }

    public Task<IReadOnlySet<Guid>> DevicesOwnerMayViewAsync(
        Guid workflowId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken)
    {
        if (DeviceSetLookupThrows)
            return Task.FromException<IReadOnlySet<Guid>>(new InvalidOperationException("The owner lookup failed."));
        lock (_hiddenFromWorkflows)
            return Task.FromResult<IReadOnlySet<Guid>>(deviceIds
                .Where(deviceId => !_hiddenFromWorkflows.Contains((workflowId, deviceId)) && !_unreadable.Contains((workflowId, deviceId)))
                .ToHashSet());
    }

    public Task<IReadOnlySet<Guid>> RunsWhoseOwnerMayViewAsync(
        IReadOnlyCollection<Guid> executionLogIds, Guid deviceId, CancellationToken cancellationToken)
    {
        lock (_runsThatLostView)
            return Task.FromResult<IReadOnlySet<Guid>>(executionLogIds.Where(id => !_runsThatLostView.Contains(id)).ToHashSet());
    }
}
