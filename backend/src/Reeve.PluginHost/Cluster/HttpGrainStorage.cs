using Orleans;
using Orleans.Runtime;
using Orleans.Serialization.Serializers;
using Orleans.Storage;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.PluginHost.Cluster;

public sealed class HttpGrainStorage(PoolBackendClient backend, IGrainStorageSerializer serializer, IActivatorProvider activators) : IGrainStorage
{
    private static readonly PoolClusterJson Json = PoolClusterJson.Default;

    public Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState) =>
        ReadStateAsync(stateName, grainId, grainState, CancellationToken.None);

    public async Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState, CancellationToken cancellationToken)
    {
        var reply = await backend.PostAsync(PoolClusterRoutes.StorageRead, new GrainStateKey(stateName, grainId.ToString()), Json.GrainStateKey, cancellationToken).ConfigureAwait(false);
        var read = reply.Read(Json.GrainStateRead);
        grainState.State = read is { Exists: true, State: { } bytes } ? serializer.Deserialize<T>(BinaryData.FromBytes(bytes)) : activators.GetActivator<T>().Create();
        grainState.ETag = read.ETag;
        grainState.RecordExists = read.Exists;
    }

    public Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState) =>
        WriteStateAsync(stateName, grainId, grainState, CancellationToken.None);

    public async Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState, CancellationToken cancellationToken)
    {
        var request = new GrainStateWriteRequest(stateName, grainId.ToString(), serializer.Serialize(grainState.State).ToArray(), grainState.ETag);
        var reply = await backend.PostAsync(PoolClusterRoutes.StorageWrite, request, Json.GrainStateWriteRequest, cancellationToken).ConfigureAwait(false);
        switch (reply)
        {
            case PoolBackendReply.Conflicted conflicted:
                throw Inconsistent(conflicted, stateName, grainId);
            default:
                grainState.ETag = reply.Read(Json.GrainStateWritten).ETag;
                grainState.RecordExists = true;
                break;
        }
    }

    public Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState) =>
        ClearStateAsync(stateName, grainId, grainState, CancellationToken.None);

    public async Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState, CancellationToken cancellationToken)
    {
        var request = new GrainStateClearRequest(stateName, grainId.ToString(), grainState.ETag);
        var reply = await backend.PostAsync(PoolClusterRoutes.StorageClear, request, Json.GrainStateClearRequest, cancellationToken).ConfigureAwait(false);
        switch (reply)
        {
            case PoolBackendReply.Conflicted conflicted:
                throw Inconsistent(conflicted, stateName, grainId);
            default:
                grainState.ETag = null;
                grainState.RecordExists = false;
                grainState.State = activators.GetActivator<T>().Create();
                break;
        }
    }

    private static InconsistentStateException Inconsistent(PoolBackendReply.Conflicted conflicted, string stateName, GrainId grainId)
    {
        var conflict = conflicted.Read(Json.GrainStateConflict);
        return new InconsistentStateException(
            $"The stored state of {stateName} {grainId} changed since it was read.",
            conflict.StoredETag ?? string.Empty,
            conflict.CurrentETag ?? string.Empty);
    }
}
