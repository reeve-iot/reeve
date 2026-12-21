namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public interface IPoolCertificateAuthority
{
    Task<IssuedCertificate> IssueForPoolAsync(string poolId, string tokenFingerprint, CancellationToken cancellationToken);

    Task<IssuedCertificate> IssueBackendClientAsync(CancellationToken cancellationToken);

    Task<IssuedCertificate> IssueBackendSiloAsync(CancellationToken cancellationToken);
}
