namespace Reeve.Infrastructure.BackendCluster;

public interface IReplicaRequestHandler<TRequest, TAnswer>
{
    Task<TAnswer> HandleAsync(TRequest request, CancellationToken ct);
}
