using Orleans;
using Orleans.Placement;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Workloads.Gateway.Sessions;

[PreferLocalPlacement]
internal sealed class AdapterSessionGrain(
    [PersistentState("adapterSession")] IPersistentState<AdapterSessionState> saved, IBackendReplicas replicas) : Grain, IAdapterSessionGrain
{
    private bool uncertain;

    public async Task<HeldAdapterSession?> OpenAsync(HeldAdapterSession opened)
    {
        var held = Active(await ReadAsync());
        if (held?.SessionId == opened.SessionId)
        {
            return null;
        }

        if (held?.ConnectedAt > opened.ConnectedAt)
        {
            return opened;
        }

        await WriteAsync(opened);
        return held;
    }

    public async Task CloseAsync(Guid sessionId)
    {
        if ((await ReadAsync())?.SessionId == sessionId)
        {
            await WriteAsync(null);
        }
    }

    public async Task<string?> WhereAsync() => Active(await ReadAsync())?.ReplicaId;

    private HeldAdapterSession? Active(HeldAdapterSession? session) =>
        session is not null && replicas.Active.Any(replica => replica.ReplicaId == session.ReplicaId && replica.StartedAt == session.ReplicaStartedAt)
            ? session
            : null;

    private async Task<HeldAdapterSession?> ReadAsync()
    {
        if (uncertain)
        {
            await saved.ReadStateAsync();
            uncertain = false;
        }

        return saved.State.Held;
    }

    private async Task WriteAsync(HeldAdapterSession? session)
    {
        uncertain = true;
        saved.State.Held = session;
        await saved.WriteStateAsync();
        uncertain = false;
    }
}
