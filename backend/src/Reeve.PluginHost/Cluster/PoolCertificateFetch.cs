using System.Security.Cryptography.X509Certificates;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.PluginHost.Cluster;

public static class PoolCertificateFetch
{
    public static async Task<PoolIdentity> FetchAsync(PoolBackendClient backend, string token, CancellationToken cancellationToken)
    {
        var reply = await backend.PostAsync(PoolClusterRoutes.Certificate, cancellationToken).ConfigureAwait(false);
        var wire = reply.Read(PoolClusterJson.Default.PoolCertificateWire);
        return new PoolIdentity(
            wire.PoolId,
            PoolTokenFingerprint.OfToken(token),
            X509CertificateLoader.LoadPkcs12(wire.Pkcs12, null, X509KeyStorageFlags.Exportable),
            X509CertificateLoader.LoadCertificate(wire.CaCertificate));
    }
}
