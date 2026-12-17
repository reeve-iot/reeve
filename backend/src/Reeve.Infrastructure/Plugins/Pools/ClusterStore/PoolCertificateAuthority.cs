using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public sealed class PoolCertificateAuthority(PoolCaStore store, TimeProvider clock) : IPoolCertificateAuthority
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(365);

    private static readonly Oid ServerAuthentication = new("1.3.6.1.5.5.7.3.1");

    private static readonly Oid ClientAuthentication = new("1.3.6.1.5.5.7.3.2");

    private readonly Lock gate = new();

    private Task<X509Certificate2>? authority;

    public Task<IssuedCertificate> IssueForPoolAsync(string poolId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(poolId);
        return IssueAsync(PoolCertificateSubjects.ForPool(poolId), cancellationToken);
    }

    public Task<IssuedCertificate> IssueBackendClientAsync(CancellationToken cancellationToken) =>
        IssueAsync(PoolCertificateSubjects.Backend, cancellationToken);

    private async Task<IssuedCertificate> IssueAsync(string subject, CancellationToken cancellationToken)
    {
        var ca = await Authority().WaitAsync(cancellationToken).ConfigureAwait(false);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { ServerAuthentication, ClientAuthentication }, false));
        var now = clock.GetUtcNow();
        using var signed = request.Create(ca, now.AddMinutes(-5), now + Lifetime, RandomNumberGenerator.GetBytes(16));
        using var withKey = signed.CopyWithPrivateKey(key);
        return new IssuedCertificate(withKey.Export(X509ContentType.Pkcs12), ca.Export(X509ContentType.Cert));
    }

    private Task<X509Certificate2> Authority()
    {
        lock (gate)
        {
            if (authority is null || authority.IsFaulted || authority.IsCanceled)
            {
                authority = store.LoadOrCreateAsync(CancellationToken.None);
            }

            return authority;
        }
    }
}
