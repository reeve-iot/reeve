using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Secrets;

public static class VaultCertificateValidation
{
    public static X509Certificate2Collection LoadBundleOrPath(string value)
    {
        try
        {
            var pem = value.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal)
                ? value : File.ReadAllText(value);
            return LoadBundle(pem);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidOperationException("Vault CA bundle must be inline PEM content or a readable PEM file path containing certificates.", exception);
        }
    }

    public static RemoteCertificateValidationCallback CreateCallback(X509Certificate2Collection trustedRoots)
        => HostTlsTrust.FromRoots(trustedRoots).ValidationCallback;

    public static X509Certificate2Collection LoadBundle(string bundle)
    {
        var certificates = new X509Certificate2Collection();
        certificates.ImportFromPem(bundle);
        if (certificates.Count == 0) throw new InvalidOperationException("Vault CA bundle contains no certificates.");
        return certificates;
    }
}
