using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Devices.Canonical;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Waking;

internal sealed partial class DevicePropertyWaits(
    ILiveDeviceStates liveStates,
    DeviceIngestViewCache views,
    IWorkflowOwnerDeviceView ownerDeviceView,
    ILogger<DevicePropertyWaits> logger) : IWorkflowRunWaitSource
{
    public WorkflowRunWaitClaim? Claim(IEnumerable<string> keys) =>
        FirstProperty(keys) is var (key, deviceId, property)
            ? new WorkflowRunWaitClaim(
                [key],
                (executionId, waitSequence, ownerId) =>
                    AttachAsync(deviceId, new WaitingRun(executionId, property, waitSequence, ownerId)))
            : null;

    private static (string Key, Guid DeviceId, string Property)? FirstProperty(IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            if (PropertyWaitKey.TryParse(key, out var deviceId, out var property))
            {
                return (key, deviceId, property);
            }
        }

        return null;
    }

    public async Task<MachineRunDelivery?> AttachAsync(Guid deviceId, WaitingRun run)
    {
        try
        {
            var held = await liveStates.AttachAsync(deviceId, run).ConfigureAwait(false);
            var view = await views.GetAsync(deviceId, CancellationToken.None).ConfigureAwait(false);
            if (view?.ActiveSource is not { } active
                || held.FirstOrDefault(source => source.SourceId == active.Id)?.TypedStateJson is not { } typedStateJson)
            {
                return null;
            }

            using var document = JsonDocument.Parse(typedStateJson);
            if (CanonicalDeviceStateReader.ReadTypedState(document, active.Descriptor) is not { } state
                || !CanonicalDeviceStateMap.Build(state, active.Descriptor).TryGetValue(run.Property, out var stored)
                || !PropertyWakes.TryReadWakingValue(stored, out var value))
            {
                return null;
            }

            var viewing = await ownerDeviceView
                .OwnersWhoMayViewAsync([run.OwnerId], deviceId, CancellationToken.None)
                .ConfigureAwait(false);
            if (!viewing.Contains(run.OwnerId))
            {
                return null;
            }

            return new MachineRunDelivery(
                PropertyWaitKey.Of(deviceId, run.Property), run.WaitSequence, null, PropertyWakes.Variables(value));
        }
        catch (Exception exception)
        {
            LogAttachFailed(logger, exception, run.ExecutionId, run.Property, deviceId);
            return null;
        }
    }

    public void Detach(Guid executionId, string key, long waitSequence)
    {
        if (!PropertyWaitKey.TryParse(key, out var deviceId, out _))
        {
            return;
        }

        using var flow = ExecutionContext.SuppressFlow();
        _ = DetachInBackgroundAsync(deviceId, executionId, waitSequence);
    }

    private async Task DetachInBackgroundAsync(Guid deviceId, Guid executionId, long waitSequence)
    {
        try
        {
            await liveStates.DetachAsync(deviceId, executionId, waitSequence).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogDetachFailed(logger, exception, executionId, waitSequence, deviceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The workflow run {ExecutionId} could not attach its wait for {Property} to device {DeviceId}; it may miss reports and then ends at its timeout.")]
    private static partial void LogAttachFailed(ILogger logger, Exception exception, Guid executionId, string property, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The wait {WaitSequence} of the workflow run {ExecutionId} could not be detached from device {DeviceId}; the entry stays until the next report of the property.")]
    private static partial void LogDetachFailed(ILogger logger, Exception exception, Guid executionId, long waitSequence, Guid deviceId);
}
