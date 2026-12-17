using System.Security.Cryptography.X509Certificates;

namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public sealed record IssuedCertificate(byte[] Pkcs12, byte[] CaCertificate)
{
    public X509Certificate2 LoadCertificate() => X509CertificateLoader.LoadPkcs12(Pkcs12, null, X509KeyStorageFlags.Exportable);

    public X509Certificate2 LoadCaCertificate() => X509CertificateLoader.LoadCertificate(CaCertificate);
}
