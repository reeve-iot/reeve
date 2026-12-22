using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Devices.Reconciling;

namespace Reeve.Infrastructure.Automations;

internal sealed class GenerationTriggerSyncSource(
    IConfigView<AutomationState> automations,
    IConfigView<DeviceState> devices,
    IReplicaPhase phase) : ITriggerSyncSource
{
    public Task<TriggerSyncInput?> TryReadAsync(CancellationToken cancellationToken) =>
        Task.FromResult(automations.TryGet() is { } automation && devices.TryGet() is { } device
            ? new TriggerSyncInput(automation.EnabledTriggers, id => device.Devices.ContainsKey(id))
            : null);

    public async Task WaitUntilServingAsync(TimeSpan bound, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(bound);
        try
        {
            var seen = phase.Current;
            while (seen != ReplicaPhase.Serving)
                seen = await phase.WaitForChangeAsync(seen, linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }
}
