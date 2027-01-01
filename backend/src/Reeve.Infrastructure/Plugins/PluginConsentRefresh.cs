using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginConsentRefresh(IWorkloadConsentEnforcer? enforcer, IClusterBus bus, ILogger logger)
{
    public async Task RefreshAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        try
        {
            if (enforcer is not null)
            {
                await enforcer.EnforceModuleAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
            }

            await bus.PublishConsentChangedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The workload consent of '{PluginTypeId}' could not be refreshed after its update ended.", pluginTypeId);
        }
    }
}

internal static class ConsentChangedAnnouncement
{
    public static Task PublishConsentChangedAsync(this IClusterBus bus, CancellationToken cancellationToken) =>
        bus.PublishAsync(
            ClusterChannels.WorkloadReconcileRequest,
            new WorkloadReconcileRequestMessage(InstanceId: null, Reason: "ConsentChanged"),
            cancellationToken);
}
