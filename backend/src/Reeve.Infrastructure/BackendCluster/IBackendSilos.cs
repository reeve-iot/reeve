namespace Reeve.Infrastructure.BackendCluster;

public interface IBackendSilos
{
    Task<int> CountActiveAsync(CancellationToken cancellationToken);
}
