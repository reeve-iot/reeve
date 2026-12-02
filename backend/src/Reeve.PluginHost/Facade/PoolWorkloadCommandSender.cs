using System.Text.Json;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolWorkloadCommandSender(Guid instanceId, HostCalls calls) : IWorkloadCommandSender
{
    public async ValueTask<WorkloadCommandDispatch> SendAdapterCommandAsync(string workloadId, AdapterCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workloadId);
        ArgumentNullException.ThrowIfNull(command);
        return await calls.CallAsync(
            HostTargets.WorkloadsSend,
            () => new WorkloadsSendRequest(instanceId, workloadId, WriteCommand(command)),
            PoolPluginJson.Default.WorkloadsSendRequest,
            PoolPluginJson.Default.WorkloadCommandDispatch,
            ct).ConfigureAwait(false);
    }

    public async Task<WorkloadCommandAwaitResult> SendAdapterCommandAndAwaitAsync(string workloadId, AdapterCommand command, TimeSpan timeout, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workloadId);
        ArgumentNullException.ThrowIfNull(command);
        var timeoutMs = PoolTimeouts.ToMilliseconds(timeout);
        var answer = await calls.CallAsync(
            HostTargets.WorkloadsSendAwait,
            () => new WorkloadsSendAwaitRequest(instanceId, workloadId, WriteCommand(command), timeoutMs),
            PoolPluginJson.Default.WorkloadsSendAwaitRequest,
            PoolPluginJson.Default.WorkloadAwaitResponse,
            ct,
            timeout + PoolHostServices.TimedCallMargin).ConfigureAwait(false);
        return new WorkloadCommandAwaitResult(answer.Outcome, ReadResponse(answer.Response));
    }

    public async ValueTask<WorkloadSessionOwnership> GetSessionOwnershipAsync(string workloadId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workloadId);
        var answer = await calls.CallAsync(
            HostTargets.WorkloadsOwnership,
            new WorkloadsOwnershipRequest(instanceId, workloadId),
            PoolPluginJson.Default.WorkloadsOwnershipRequest,
            PoolPluginJson.Default.WorkloadOwnershipResponse,
            ct).ConfigureAwait(false);
        return answer.Ownership;
    }

    private static JsonElement WriteCommand(AdapterCommand command)
    {
        try
        {
            return JsonSerializer.SerializeToElement(command, AdapterProtocolJsonContext.Default.AdapterCommand);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            throw new PoolCallException(HostFaultCodes.ArgumentInvalid, $"The adapter command {command.CommandKind} cannot be written as JSON.");
        }
    }

    private static AdapterCommandResponse? ReadResponse(JsonElement? element)
    {
        if (element is not { } value)
        {
            return null;
        }

        try
        {
            return value.Deserialize(AdapterProtocolJsonContext.Default.AdapterCommandResponse)
                ?? throw new PoolCallException(PluginCallCodes.ValueNotCarried, "The adapter response is empty.");
        }
        catch (Exception exception) when (exception is JsonException or PoolCallException)
        {
            throw HostCalls.ToPluginException(
                exception as PoolCallException ?? new PoolCallException(PluginCallCodes.ValueNotCarried, "The adapter response does not bind to AdapterCommandResponse."),
                HostTargets.WorkloadsSendAwait);
        }
    }
}
