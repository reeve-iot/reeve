using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Generations;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Devices.MissingReferences;

namespace Reeve.Tests.Shared;

internal static class TestMatchGate
{
    public static AutomationTriggerMatchGate Over(
        IServiceScopeFactory scopeFactory,
        IWorkflowOwnerDeviceView? ownerDeviceView = null,
        IConfigView<AutomationState>? automations = null) =>
        new(scopeFactory, automations ?? NothingProjected, new TriggerStateConditionRegistry([]), NoRemovedDevices,
            ownerDeviceView ?? EveryDeviceVisible, NullLogger<AutomationTriggerMatchGate>.Instance);

    public static IConfigView<AutomationState> NothingProjected { get; } = new UnloadedAutomations();

    public static IRemovedDeviceRunCheck NoRemovedDevices { get; } = new NoRemovedDeviceCheck();

    public static IWorkflowOwnerDeviceView EveryDeviceVisible { get; } = new HidingOwnerDeviceView();

    private sealed class UnloadedAutomations : IConfigView<AutomationState>
    {
        public AutomationState? TryGet() => null;
    }

    private sealed class NoRemovedDeviceCheck : IRemovedDeviceRunCheck
    {
        public Task<bool> StoppedForRemovedDeviceAsync(Guid automationId, CancellationToken cancellationToken) => Task.FromResult(false);
    }
}

internal sealed class HidingOwnerDeviceView : IWorkflowOwnerDeviceView
{
    private readonly HashSet<(Guid OwnerId, Guid DeviceId)> _hidden = [];
    private readonly HashSet<(Guid OwnerId, Guid DeviceId)> _unreadable = [];
    private readonly HashSet<Guid> _ownersThatLostView = [];

    public void Hide(Guid ownerId, Guid deviceId)
    {
        lock (_hidden) _hidden.Add((ownerId, deviceId));
    }

    public void FailLookup(Guid ownerId, Guid deviceId)
    {
        lock (_hidden) _unreadable.Add((ownerId, deviceId));
    }

    public void Show(Guid ownerId, Guid deviceId)
    {
        lock (_hidden)
        {
            _hidden.Remove((ownerId, deviceId));
            _unreadable.Remove((ownerId, deviceId));
        }
    }

    public void LoseView(Guid ownerId)
    {
        lock (_ownersThatLostView) _ownersThatLostView.Add(ownerId);
    }

    public Task<OwnerDeviceAnswer> OwnerMayViewAsync(Guid ownerId, Guid deviceId)
    {
        lock (_hidden)
            return Task.FromResult(
                _unreadable.Contains((ownerId, deviceId)) ? OwnerDeviceAnswer.Unknown
                : _hidden.Contains((ownerId, deviceId)) ? OwnerDeviceAnswer.MayNotView
                : OwnerDeviceAnswer.MayView);
    }

    public bool DeviceSetLookupThrows { get; set; }

    public Task<IReadOnlySet<Guid>> DevicesOwnerMayViewAsync(
        Guid ownerId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken)
    {
        if (DeviceSetLookupThrows)
            return Task.FromException<IReadOnlySet<Guid>>(new InvalidOperationException("The owner lookup failed."));
        lock (_hidden)
            return Task.FromResult<IReadOnlySet<Guid>>(deviceIds
                .Where(deviceId => !_hidden.Contains((ownerId, deviceId)) && !_unreadable.Contains((ownerId, deviceId)))
                .ToHashSet());
    }

    public Task<IReadOnlySet<Guid>> OwnersWhoMayViewAsync(
        IReadOnlyCollection<Guid> ownerIds, Guid deviceId, CancellationToken cancellationToken)
    {
        lock (_ownersThatLostView)
            return Task.FromResult<IReadOnlySet<Guid>>(ownerIds.Where(id => !_ownersThatLostView.Contains(id)).ToHashSet());
    }
}
