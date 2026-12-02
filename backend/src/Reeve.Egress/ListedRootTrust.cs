using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Reeve.Egress;

public static class ListedRootTrust
{
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    private static readonly ConditionalWeakTable<X509Chain, IReadOnlyList<string>> Refused = new();

    public static bool IsTrusted(X509Certificate2Collection roots, X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (roots.Count == 0 || certificate is null || (errors & SslPolicyErrors.RemoteCertificateChainErrors) == 0)
        {
            return false;
        }

        using var listed = new X509Chain();
        listed.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        listed.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        listed.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthentication));
        listed.ChainPolicy.CustomTrustStore.AddRange(roots);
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

    public static IReadOnlyList<string>? RefusedStatus(X509Chain chain) => Refused.TryGetValue(chain, out var status) ? status : null;

    private static IReadOnlyList<string> StillStanding(X509Chain platform, X509Chain listed)
    {
        var remaining = TlsRejection.StatusNames(listed.ChainStatus);
        var shared = TlsRejection.StatusNames(platform.ChainStatus).Intersect(remaining).ToArray();
        return shared.Length > 0 ? shared : remaining;
    }
}
