using System.Net;
using Reeve.Infrastructure.Security;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.Infrastructure.Tests.Security;

internal sealed class TestAllowlist
{
    public HashSet<string> AllowedHosts { get; set; } = [];

    public HashSet<string> AllowedPrivateHosts { get; set; } = [];

    public HashSet<IPAddress> AllowedAddresses { get; set; } = [];
}

internal sealed class TestEgressAllowlistProvider : IEgressAllowlistProvider
{
    public EgressAllowlistSnapshot Current { get; set; }

    public TestEgressAllowlistProvider(EgressAllowlistSnapshot snapshot) => Current = snapshot;

    public static TestEgressAllowlistProvider FromOptions(TestAllowlist allowlist) =>
        new(BuildSnapshot(allowlist));

    public static SsrfGuard GuardWith(TestAllowlist allowlist) =>
        new(Microsoft.Extensions.Options.Options.Create(new SsrfGuardOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SsrfGuard>.Instance,
            HostTlsTrust.None, CertificateRejectionAlertReporter.None, allowlistProvider: FromOptions(allowlist));

    public static EgressAllowlistSnapshot BuildSnapshot(TestAllowlist allowlist) =>
        new(allowlist.AllowedHosts.Select(host => SsrfHostPattern.TryParse(host)!).ToList(),
            allowlist.AllowedPrivateHosts.Select(host => SsrfHostPattern.TryParse(host)!).ToList(),
            allowlist.AllowedAddresses.Select(EgressAddresses.Normalize).ToHashSet());

    public static EgressAllowlistSnapshot Empty { get; } =
        new([], [], new HashSet<IPAddress>());
}
