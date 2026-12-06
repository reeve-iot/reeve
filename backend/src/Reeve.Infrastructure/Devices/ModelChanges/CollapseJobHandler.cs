using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Repairs;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed partial class CollapseJobHandler(
    IDeviceModelGate gate,
    IPluginDeviceRuntimeService runtime,
    IPluginDeviceOwnershipIndex ownership,
    IPluginIssueRegistryFactory registries,
    ILogger<CollapseJobHandler> logger) : IDeviceModelCollapseHandler
{
    public async Task<Guid?> HandleAsync(DeviceModelJob job, CancellationToken cancellationToken)
    {
        if (job.SourceId is not { } sourceId || CollapseWithRehome.ReadRequest(job.Options) is not { } request)
        {
            logger.LogError("Collapse job {JobId} holds no readable collapse and is dropped.", job.Id);
            return null;
        }
        var collapsed = await gate.ApplyDeferredCollapseAsync(sourceId, request, cancellationToken).ConfigureAwait(false);
        if (collapsed is null) return null;
        if (logger.IsEnabled(LogLevel.Information))
        {
            var loggedSources = string.Join(", ", collapsed.RemovedSources.Select(removed => removed.ExternalId));
            var loggedOldDevices = string.Join(", ", collapsed.OldDeviceIds);
            var loggedRetired = string.Join(", ", collapsed.RetiredDeviceIds);
            LogDeferredCollapseApplied(logger, collapsed.NewDeviceId, collapsed.EventId, loggedSources, loggedOldDevices, loggedRetired);
        }
        foreach (var message in collapsed.Ignored)
            logger.LogWarning("Deferred collapse into {DeviceId} could not carry a mapping: {Reason}", collapsed.NewDeviceId, message);
        foreach (var removed in collapsed.RemovedSources) ownership.Remove(request.PluginInstanceId, removed.ExternalId);
        foreach (var removed in collapsed.RemovedSources)
            await DeviceReportRejectionAlerts.ClearStoredAsync(registries.Create(request.PluginInstanceId), removed.ExternalId, logger, cancellationToken).ConfigureAwait(false);
        foreach (var oldDeviceId in collapsed.OldDeviceIds)
            await AnnounceAsync(() => runtime.NotifyRehomedAsync(oldDeviceId, collapsed.NewDeviceId, cancellationToken: cancellationToken), oldDeviceId).ConfigureAwait(false);
        return collapsed.EventId;
    }

    private async Task AnnounceAsync(Func<Task> notify, Guid deviceId)
    {
        try { await notify().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Change for device {DeviceId} was not announced after the collapse; viewers and the bridge catch up on their next refresh.", deviceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deferred collapse into {DeviceId} (event {EventId}) replaced sources {Sources} of devices {OldDevices}, retired {Retired}.")]
    private static partial void LogDeferredCollapseApplied(
        ILogger logger,
        Guid deviceId,
        Guid? eventId,
        string sources,
        string oldDevices,
        string retired);
}
