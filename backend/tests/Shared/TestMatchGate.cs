using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Devices.MissingReferences;

namespace Reeve.Tests.Shared;

internal static class TestMatchGate
{
    public static AutomationTriggerMatchGate Over(IServiceScopeFactory scopeFactory, IWorkflowOwnerDeviceView? ownerDeviceView = null) =>
        new(scopeFactory, new TriggerStateConditionRegistry([]), NoRemovedDevices, ownerDeviceView ?? EveryDeviceVisible,
            NullLogger<AutomationTriggerMatchGate>.Instance);

    public static IRemovedDeviceRunCheck NoRemovedDevices { get; } = new NoRemovedDeviceCheck();

    public static IWorkflowOwnerDeviceView EveryDeviceVisible { get; } = new HidingOwnerDeviceView();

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
