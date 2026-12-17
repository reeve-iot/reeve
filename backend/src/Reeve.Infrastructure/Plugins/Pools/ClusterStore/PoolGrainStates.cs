using Orleans.Runtime;
using Orleans.Storage;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public abstract record GrainStateOutcome
{
    private GrainStateOutcome()
    {
    }

    public sealed record Written(string? ETag) : GrainStateOutcome;

    public sealed record Cleared(string? ETag) : GrainStateOutcome;

    public sealed record Conflicted(string? StoredETag, string? CurrentETag) : GrainStateOutcome;
}

public sealed class PoolGrainStates(PoolClusterStores stores)
{
    public async Task<GrainStateRead> ReadAsync(PoolScope scope, GrainStateKey key, CancellationToken cancellationToken)
    {
        var storage = await stores.StorageAsync(scope).ConfigureAwait(false);
        var state = new PoolOpaqueGrainState();
        await storage.ReadStateAsync(key.GrainType, ParseGrainId(key.GrainId), state, cancellationToken).ConfigureAwait(false);
        return new GrainStateRead(state.RecordExists, state.RecordExists ? state.State.Payload : null, state.ETag);
    }

    public Task<GrainStateOutcome> WriteAsync(PoolScope scope, GrainStateWriteRequest request, CancellationToken cancellationToken) =>
        ConflictAwareAsync(async () =>
        {
            var storage = await stores.StorageAsync(scope).ConfigureAwait(false);
            var state = new PoolOpaqueGrainState { State = new PoolOpaqueState { Payload = request.State }, ETag = CheckedETag(request.ETag) };
            await storage.WriteStateAsync(request.GrainType, ParseGrainId(request.GrainId), state, cancellationToken).ConfigureAwait(false);
            return new GrainStateOutcome.Written(state.ETag);
        });

    public Task<GrainStateOutcome> ClearAsync(PoolScope scope, GrainStateClearRequest request, CancellationToken cancellationToken) =>
        ConflictAwareAsync(async () =>
        {
            var storage = await stores.StorageAsync(scope).ConfigureAwait(false);
            var state = new PoolOpaqueGrainState { ETag = CheckedETag(request.ETag) };
            await storage.ClearStateAsync(request.GrainType, ParseGrainId(request.GrainId), state, cancellationToken).ConfigureAwait(false);
            return new GrainStateOutcome.Cleared(state.ETag);
        });

    private static async Task<GrainStateOutcome> ConflictAwareAsync(Func<Task<GrainStateOutcome>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (InconsistentStateException conflict)
        {
            return new GrainStateOutcome.Conflicted(conflict.StoredEtag, conflict.CurrentEtag);
        }
    }

    private static string? CheckedETag(string? eTag) =>
        eTag is null || int.TryParse(eTag, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)
            ? eTag
            : throw new PoolClusterWireException("The ETag is not a version number.");

    private static GrainId ParseGrainId(string text)
    {
        try
        {
            return GrainId.Parse(text);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            throw new PoolClusterWireException("The grain id is not a grain id.", exception);
        }
    }
}
