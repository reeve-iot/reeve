using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Devices.Reconciling;

namespace Reeve.Infrastructure.Automations;

internal sealed class GenerationTriggerSyncSource(
    IConfigActionRunner runner,
    IConfigView<AutomationState> automations,
    IConfigView<DeviceState> devices,
    IReplicaPhase phase) : ITriggerSyncSource
{
    public async Task<TriggerSyncInput?> TryReadAsync(CancellationToken cancellationToken)
    {
        TriggerSyncInput? input = null;
        var ran = await runner.TryRunAsync(_ =>
        {
            var automation = automations.TryGet() ?? throw new InvalidOperationException("The pin holds no automation state.");
            var device = devices.TryGet() ?? throw new InvalidOperationException("The pin holds no device state.");
            input = new TriggerSyncInput(automation.EnabledTriggers, id => device.Devices.ContainsKey(id));
            return Task.CompletedTask;
        }, cancellationToken);
        return ran ? input : null;
    }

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
