namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public interface IPoolCertificateAuthority
{
    Task<IssuedCertificate> IssueForPoolAsync(string poolId, CancellationToken cancellationToken);

    Task<IssuedCertificate> IssueBackendClientAsync(CancellationToken cancellationToken);
}
