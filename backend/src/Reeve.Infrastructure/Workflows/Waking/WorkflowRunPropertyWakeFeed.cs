using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workflows.Waking;

internal sealed class WorkflowRunPropertyWakeFeed(
    InfrastructureTypedDeviceStateFeed feed,
    IWorkflowRunWaker waker,
    IWorkflowOwnerDeviceView ownerDeviceView,
    ILogger<WorkflowRunPropertyWakeFeed> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        feed.SubscribeCanonical(OnStateAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        feed.UnsubscribeCanonical(OnStateAsync);
        return Task.CompletedTask;
    }

    internal async Task OnStateAsync(
        TypedDeviceSnapshot snapshot,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalState,
        InfrastructureTypedDeviceStateFeed.CanonicalStateStamp stamp,
        CancellationToken cancellationToken)
    {
        try
        {
            await waker
                .ReportAsync(snapshot.LogicalDeviceId, canonicalState, stamp.WaitingRuns, ownerDeviceView, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Waking the runs waiting on a property of device {DeviceId} failed; a run it did not reach did not get this report.",
                snapshot.LogicalDeviceId);
        }
    }
}
