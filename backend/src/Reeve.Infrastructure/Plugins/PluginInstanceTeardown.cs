using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

using RunningEntry = (Reeve.PluginAbstractions.IReevePlugin Plugin, InfrastructureDeviceEventSink EventSink, string PluginTypeId, string AssemblyPath, Reeve.PluginAbstractions.IPluginFactory Factory, Reeve.PluginAbstractions.IPluginHostServices HostServices, long Incarnation);

internal sealed class PluginInstanceTeardown(PluginInstanceManager owner, Guid instanceId)
{
    private ILogger Logger => owner.Logger;

    internal async Task<PluginInstanceManager.CallExit> StopAsync(
        RunningEntry? detached, CancellationToken cancellationToken, bool preserveStandingFault)
    {
        owner.RecoveryBackoff.Reset(instanceId);
        if (!preserveStandingFault)
            owner.FaultedPlugins.TryRemove(instanceId, out _);
        owner.SecretWaits.Clear(instanceId);
        if (detached is not { } entry)
        {
            await owner.WorkloadIngestion.RetireAsync(instanceId, blockFutureResolutions: false).ConfigureAwait(false);
            if (owner.RuntimeRecords.Get(instanceId) is { Status: not InstanceStatus.Stopped } record)
                owner.RuntimeRecords.SetFinal(instanceId, record.PluginTypeId, record.Version, InstanceStatus.Stopped);
            owner.RuntimeRecords.NoteStopCompleted(instanceId);
            return new PluginInstanceManager.CallExit(new CallResult.Stopped(), null);
        }

        return await StopRunningAsync(entry, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PluginInstanceManager.CallExit> StopRunningAsync(RunningEntry entry, CancellationToken cancellationToken)
    {
        var version = owner.RunningVersionOf(instanceId);
        owner.RuntimeRecords.SetFinal(instanceId, entry.PluginTypeId, version, InstanceStatus.Stopped);
        var calls = owner.LifecycleCalls;
        var deadline = calls.Deadline();
        var (result, abandonedStop) = await CallStopAsync(calls, entry, version, deadline, cancellationToken).ConfigureAwait(false);
        ExceptionDispatchInfo? error = null;

        try
        {
            if (abandonedStop is not null)
                calls.DisposeOnceCallEnds(abandonedStop, entry.Plugin, instanceId, stopAfterLateStart: false);
            else
                await calls.CallAsync(instanceId, nameof(IReevePlugin.DisposeAsync), deadline, _ => entry.Plugin.DisposeAsync().AsTask(),
                    CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Disposing plugin instance {InstanceId} threw.", instanceId);
            error = ExceptionDispatchInfo.Capture(ex);
            if (result is not CallResult.FailedToStop)
                result = FailedToStop(entry.PluginTypeId, version, ex.Message);
        }

        try
        {
            await entry.EventSink.DisposeAsync();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Disposing the event sink of plugin instance {InstanceId} threw.", instanceId);
            error ??= ExceptionDispatchInfo.Capture(ex);
            if (result is not CallResult.FailedToStop)
                result = FailedToStop(entry.PluginTypeId, null, ex.Message);
        }

        if (entry.HostServices is IAsyncDisposable hostServicesDisposable)
            await calls.DisposeQuietlyAsync(hostServicesDisposable, instanceId).ConfigureAwait(false);
        await owner.WorkloadIngestion.RetireAsync(instanceId).ConfigureAwait(false);
        owner.RuntimeRecords.NoteStopCompleted(instanceId);

        return new PluginInstanceManager.CallExit(result, error);
    }

    private async Task<(CallResult Result, Task? AbandonedStop)> CallStopAsync(
        PluginInstanceLifecycleCalls calls, RunningEntry entry, string? version, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        try
        {
            await calls.CallAsync(instanceId, nameof(IReevePlugin.StopAsync), deadline, entry.Plugin.StopAsync, cancellationToken)
                .ConfigureAwait(false);
            PluginInstanceManager.LogPluginInstanceStopped(Logger, instanceId);
            return (new CallResult.Stopped(), null);
        }
        catch (Exception ex) when (owner.IsCallerCancellation(ex, cancellationToken))
        {
            Logger.LogWarning(ex, "Stopping plugin instance {InstanceId} was cancelled.", instanceId);
            return (owner.CancellationResult(), null);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error stopping plugin instance {InstanceId}.", instanceId);
            return (FailedToStop(entry.PluginTypeId, version, ex.Message), (ex as PluginLifecycleOverrunException)?.Abandoned);
        }
    }

    private CallResult.FailedToStop FailedToStop(string pluginTypeId, string? version, string reason)
    {
        owner.RuntimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), version, reason);
        return new CallResult.FailedToStop(reason, version);
    }
}
