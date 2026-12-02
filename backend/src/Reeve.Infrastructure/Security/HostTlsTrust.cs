using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Options;
using Reeve.Egress;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Security;

public sealed class HostTlsTrust : IHostTlsTrust
{
    private readonly X509Certificate2Collection _roots;

    public HostTlsTrust(IOptions<TlsOptions> options)
        : this(TlsOptions.LoadCertificates(options.Value.TrustedCaCertificates))
    {
    }

    private HostTlsTrust(X509Certificate2Collection roots)
    {
        _roots = roots;
        ValidationCallback = (_, certificate, chain, errors) =>
        {
            if (certificate is X509Certificate2 certificate2)
            {
                return IsTrusted(certificate2, chain, errors);
            }

            using var owned = certificate is null ? null : X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            return IsTrusted(owned, chain, errors);
        };
    }

    public static HostTlsTrust None { get; } = new(new X509Certificate2Collection());

    public static HostTlsTrust FromRoots(X509Certificate2Collection roots) => new(Copy(roots));

    public RemoteCertificateValidationCallback ValidationCallback { get; }

    public HostTlsTrust WithRoots(X509Certificate2Collection additionalRoots)
    {
        var combined = Copy(_roots);
        combined.AddRange(additionalRoots);
        return new HostTlsTrust(combined);
    }

    public bool IsTrusted(X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors errors)
        => ListedRootTrust.IsTrusted(_roots, certificate, chain, errors);

    private static X509Certificate2Collection Copy(X509Certificate2Collection source)
    {
        var copy = new X509Certificate2Collection();
        copy.AddRange(source);
        return copy;
    }
}
