using System.Security.Cryptography.X509Certificates;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.PluginHost.Cluster;

public sealed record PoolIdentity(string PoolId, X509Certificate2 Certificate, X509Certificate2 Ca)
{
    public PoolCertificateValidator SiloValidator() => PoolCertificateValidator.ForSilo(PoolId, Ca);
}
