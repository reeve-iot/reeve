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

    public Task<IssuedCertificate> IssueForPoolAsync(string poolId, string tokenFingerprint, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(poolId);
        ArgumentException.ThrowIfNullOrEmpty(tokenFingerprint);
        return IssueAsync(PoolCertificateSubjects.ForPool(poolId), tokenFingerprint, clock, cancellationToken);
    }

    public Task<IssuedCertificate> IssueBackendClientAsync(CancellationToken cancellationToken) =>
        IssueAsync(PoolCertificateSubjects.Backend, null, clock, cancellationToken);

    public Task<IssuedCertificate> IssueBackendSiloAsync(CancellationToken cancellationToken) =>
        IssueAsync(PoolCertificateSubjects.BackendSilo, null, TimeProvider.System, cancellationToken);

    private async Task<IssuedCertificate> IssueAsync(string subject, string? tokenFingerprint, TimeProvider time, CancellationToken cancellationToken)
    {
        var ca = await Authority().WaitAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var authorityEnds = new DateTimeOffset(ca.NotAfter.ToUniversalTime());
        if (authorityEnds <= now)
        {
            throw new PoolCaExpiredException(authorityEnds);
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { ServerAuthentication, ClientAuthentication }, false));
        if (tokenFingerprint is not null)
        {
            var alternativeNames = new SubjectAlternativeNameBuilder();
            alternativeNames.AddUri(new Uri(PoolCertificateToken.UriOf(tokenFingerprint)));
            request.CertificateExtensions.Add(alternativeNames.Build());
        }

        var notAfter = now + Lifetime < authorityEnds ? now + Lifetime : authorityEnds;
        using var signed = request.Create(ca, now.AddMinutes(-5), notAfter, RandomNumberGenerator.GetBytes(16));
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
