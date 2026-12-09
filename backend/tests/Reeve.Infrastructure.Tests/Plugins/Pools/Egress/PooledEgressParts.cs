using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Security;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

internal sealed class PooledEgressParts : IAsyncDisposable
{
    private PooledEgressParts(PoolEgressProxyOptions? section = null, IPluginGrantStore? grantStore = null)
    {
        var options = Options.Create(new SsrfGuardOptions { ConnectTimeout = TimeSpan.FromSeconds(7) });
        var guard = new SsrfGuard(
            options, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(new TestAllowlist()));
        Grants = new PoolEgressGrants(NullLogger<PoolEgressGrants>.Instance);
        Proxy = new PoolEgressProxy(
            Grants, guard, options, Options.Create(new PluginPoolsOptions { EgressProxy = section }), new SafeModeState(false, null),
            TimeProvider.System, NullLogger<PoolEgressProxy>.Instance);
        Access = new PoolEgressAccess(Grants, Proxy, options, grantStore ?? Substitute.For<IPluginGrantStore>());
    }

    public PoolEgressGrants Grants { get; }

    public PoolEgressProxy Proxy { get; }

    public PoolEgressAccess Access { get; }

    public static PoolEgressAccess WithoutGates { get; } = new PooledEgressParts().Access;

    public static PooledEgressParts NotStarted() => new();

    public static async Task<PooledEgressParts> StartAsync(PoolEgressProxyOptions? section = null, IPluginGrantStore? grantStore = null)
    {
        var parts = new PooledEgressParts(section, grantStore);
        await parts.Proxy.StartAsync(TestContext.Current.CancellationToken);
        return parts;
    }

    public ValueTask DisposeAsync() => Proxy.DisposeAsync();
}
