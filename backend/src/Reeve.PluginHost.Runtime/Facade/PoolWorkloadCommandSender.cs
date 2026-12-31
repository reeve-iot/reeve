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
            WorkloadTargets.Send,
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
            WorkloadTargets.SendAwait,
            () => new WorkloadsSendAwaitRequest(instanceId, workloadId, WriteCommand(command), timeoutMs),
            PoolPluginJson.Default.WorkloadsSendAwaitRequest,
            PoolPluginJson.Default.WorkloadAwaitResponse,
            ct,
            timeout + PoolHostServices.TimedCallMargin,
            PoolWork.WorkloadAnswers).ConfigureAwait(false);
        return new WorkloadCommandAwaitResult(answer.Outcome, ReadResponse(answer.Response));
    }

    public async ValueTask<WorkloadSessionOwnership> GetSessionOwnershipAsync(string workloadId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workloadId);
        var answer = await calls.CallAsync(
            WorkloadTargets.Ownership,
            new WorkloadsOwnershipRequest(instanceId, workloadId),
            PoolPluginJson.Default.WorkloadsOwnershipRequest,
            PoolPluginJson.Default.WorkloadOwnershipResponse,
            ct).ConfigureAwait(false);
        return answer.Ownership;
    }

    private static JsonElement WriteCommand(AdapterCommand command) =>
        JsonSerializer.SerializeToElement(command, AdapterProtocolJsonContext.Default.AdapterCommand);

    private static AdapterCommandResponse? ReadResponse(JsonElement? element)
    {
        if (element is not { } value)
        {
            return null;
        }

        try
        {
            return value.Deserialize(AdapterProtocolJsonContext.Default.AdapterCommandResponse);
        }
        catch (JsonException)
        {
            throw PoolAnswers.Malformed("The adapter response does not bind to AdapterCommandResponse.", WorkloadTargets.SendAwait);
        }
    }
}
