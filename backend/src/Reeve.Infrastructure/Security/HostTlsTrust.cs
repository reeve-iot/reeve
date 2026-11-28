using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Security;

public sealed class HostTlsTrust : IHostTlsTrust
{
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    private static readonly ConditionalWeakTable<X509Chain, IReadOnlyList<string>> Refused = new();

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
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (_roots.Count == 0 || certificate is null || (errors & SslPolicyErrors.RemoteCertificateChainErrors) == 0)
        {
            return false;
        }

        using var listed = new X509Chain();
        listed.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        listed.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        listed.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthentication));
        listed.ChainPolicy.CustomTrustStore.AddRange(_roots);
        if (chain is not null)
        {
            listed.ChainPolicy.ExtraStore.AddRange(chain.ChainPolicy.ExtraStore);
            foreach (var element in chain.ChainElements.Cast<X509ChainElement>().Skip(1))
            {
                listed.ChainPolicy.ExtraStore.Add(element.Certificate);
            }
        }

        var built = listed.Build(certificate);
        if (!built || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0)
        {
            if (chain is not null) Refused.AddOrUpdate(chain, StillStanding(chain, listed));
            return false;
        }

        return true;
    }

    private static IReadOnlyList<string> StillStanding(X509Chain platform, X509Chain listed)
    {
        var remaining = TlsRejection.StatusNames(listed.ChainStatus);
        var shared = TlsRejection.StatusNames(platform.ChainStatus).Intersect(remaining).ToArray();
        return shared.Length > 0 ? shared : remaining;
    }

    internal static IReadOnlyList<string>? RefusedStatus(X509Chain chain) => Refused.TryGetValue(chain, out var status) ? status : null;

    private static X509Certificate2Collection Copy(X509Certificate2Collection source)
    {
        var copy = new X509Certificate2Collection();
        copy.AddRange(source);
        return copy;
    }
}
