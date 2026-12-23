using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Workloads.Gateway.Sessions;

internal sealed class AdapterSessionRequestHandler(WorkloadSessionRegistry registry) :
    IReplicaRequestHandler<ReadAdapterSessions, WorkloadSessionInfo[]>,
    IReplicaRequestHandler<SendAdapterCommand, WorkloadCommandAwaitOutcome>,
    IReplicaRequestHandler<CloseAdapterSession, bool>
{
    public Task<WorkloadSessionInfo[]> HandleAsync(ReadAdapterSessions request, CancellationToken ct) =>
        Task.FromResult(registry.ReadHere(request.WorkloadId));

    public Task<WorkloadCommandAwaitOutcome> HandleAsync(SendAdapterCommand request, CancellationToken ct) =>
        registry.SendHereAsync(request.WorkloadId, request.Command, request.AwaitResponseFor, ct).AsTask();

    public Task<bool> HandleAsync(CloseAdapterSession request, CancellationToken ct) => registry.CloseHereAsync(request, ct);
}
