using System.Text.Json;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class WorkloadHostEndpoints(HostEndpoints endpoints) : IPoolHostEndpoints
{
    public void Register(PoolSession session, PoolReplicaId replicaId)
    {
        var empty = PoolProtocolJson.Default.PoolEmpty;
        var json = PoolPluginJson.Default;

        endpoints.Handle(session, replicaId, HostTargets.WorkloadsSend, json.WorkloadsSendRequest, json.WorkloadCommandDispatch, request => request.InstanceId, SendAsync);
        endpoints.Handle(session, replicaId, HostTargets.WorkloadsSendAwait, json.WorkloadsSendAwaitRequest, json.WorkloadAwaitResponse, request => request.InstanceId, SendAwaitAsync);
        endpoints.Handle(session, replicaId, HostTargets.WorkloadsOwnership, json.WorkloadsOwnershipRequest, json.WorkloadOwnershipResponse, request => request.InstanceId, OwnershipAsync);
        endpoints.Handle(session, replicaId, HostTargets.WorkloadsEndpoint, json.WorkloadsEndpointRequest, json.WorkloadEndpointResponse, request => request.InstanceId, EndpointAsync);
        endpoints.Handle(session, replicaId, HostTargets.ObservationFreshness, json.ObservationFreshnessRequest, json.ObservationFreshness, request => request.InstanceId, FreshnessAsync);
        endpoints.Handle(session, replicaId, HostTargets.ObservationCatchUp, json.ObservationCatchUpRequest, json.ObservationFreshness, request => request.InstanceId, CatchUpAsync);
        endpoints.Handle(session, replicaId, HostTargets.ObservationCheckpoint, json.ObservationCheckpointRequest, empty, request => request.InstanceId, CheckpointAsync);
    }

    private static async Task<WorkloadCommandDispatch> SendAsync(PooledBinding binding, WorkloadsSendRequest request, CancellationToken cancellationToken)
    {
        var sender = HostEndpoints.Facade<IWorkloadCommandSender>(binding);
        return await sender.SendAdapterCommandAsync(request.WorkloadId, ReadCommand(request.Command), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<WorkloadAwaitResponse> SendAwaitAsync(PooledBinding binding, WorkloadsSendAwaitRequest request, CancellationToken cancellationToken)
    {
        var sender = HostEndpoints.Facade<IWorkloadCommandSender>(binding);
        var result = await sender
            .SendAdapterCommandAndAwaitAsync(request.WorkloadId, ReadCommand(request.Command), ReadTimeout(request.TimeoutMs), cancellationToken)
            .ConfigureAwait(false);
        var response = result.Response is null
            ? (JsonElement?)null
            : JsonSerializer.SerializeToElement(result.Response, AdapterProtocolJsonContext.Default.AdapterCommandResponse);
        return new WorkloadAwaitResponse(result.Outcome, response);
    }

    private static async Task<WorkloadOwnershipResponse> OwnershipAsync(PooledBinding binding, WorkloadsOwnershipRequest request, CancellationToken cancellationToken)
    {
        var ownership = await HostEndpoints.Facade<IWorkloadCommandSender>(binding).GetSessionOwnershipAsync(request.WorkloadId, cancellationToken).ConfigureAwait(false);
        return new WorkloadOwnershipResponse(ownership);
    }

    private static async Task<WorkloadEndpointResponse> EndpointAsync(PooledBinding binding, WorkloadsEndpointRequest request, CancellationToken cancellationToken)
    {
        var host = await HostEndpoints.Facade<IWorkloadEndpointResolver>(binding).TryResolveWorkloadHostAsync(request.WorkloadId, cancellationToken).ConfigureAwait(false);
        return new WorkloadEndpointResponse(host);
    }

    private static async Task<ObservationFreshness> FreshnessAsync(PooledBinding binding, ObservationFreshnessRequest request, CancellationToken cancellationToken) =>
        await HostEndpoints.Facade<IWorkloadObservationView>(binding).GetFreshnessAsync(request.TargetInstanceId, cancellationToken).ConfigureAwait(false);

    private static async Task<ObservationFreshness> CatchUpAsync(PooledBinding binding, ObservationCatchUpRequest request, CancellationToken cancellationToken) =>
        await HostEndpoints.Facade<IWorkloadObservationView>(binding)
            .CatchUpAsync(request.TargetInstanceId, ReadCatchUpTimeout(request.TimeoutMs), cancellationToken)
            .ConfigureAwait(false);

    private static async Task<PoolEmpty> CheckpointAsync(PooledBinding binding, ObservationCheckpointRequest request, CancellationToken cancellationToken)
    {
        await HostEndpoints.Facade<IWorkloadObservationView>(binding).RequestCheckpointAsync(request.TargetInstanceId, cancellationToken).ConfigureAwait(false);
        return new PoolEmpty();
    }

    private static AdapterCommand ReadCommand(JsonElement element)
    {
        try
        {
            return element.Deserialize(AdapterProtocolJsonContext.Default.AdapterCommand)
                ?? throw new ArgumentException("The adapter command is empty.");
        }
        catch (JsonException)
        {
            throw new ArgumentException("The adapter command does not bind to AdapterCommand.");
        }
    }

    private static TimeSpan ReadTimeout(long milliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(milliseconds, 0L);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(milliseconds, int.MaxValue);
        return TimeSpan.FromMilliseconds(milliseconds);
    }

    private static TimeSpan ReadCatchUpTimeout(long milliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(milliseconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(milliseconds, int.MaxValue);
        return TimeSpan.FromMilliseconds(milliseconds);
    }
}
