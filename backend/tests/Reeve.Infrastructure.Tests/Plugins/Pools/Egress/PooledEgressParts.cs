using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Security;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

internal sealed class PooledEgressParts : IAsyncDisposable
{
    private PooledEgressParts(
        PoolEgressProxyOptions? section = null, IPluginGrantStore? grantStore = null, IServiceScopeFactory? scopes = null, PoolLaunches? launches = null)
    {
        var options = Options.Create(new SsrfGuardOptions { ConnectTimeout = TimeSpan.FromSeconds(7) });
        var guard = new SsrfGuard(
            options, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(new TestAllowlist()));
        Grants = new PoolEgressGrants(NullLogger<PoolEgressGrants>.Instance);
        Proxy = new PoolEgressProxy(
            Grants, guard, options, Options.Create(new PluginPoolsOptions { EgressProxy = section }), new SafeModeState(false, null),
            TimeProvider.System, NullLogger<PoolEgressProxy>.Instance);
        Access = new PoolEgressAccess(
            Grants, Proxy, options, grantStore ?? Substitute.For<IPluginGrantStore>(), scopes ?? EmptyScopes(), launches ?? TestPoolLaunches.Child());
    }

    public PoolEgressGrants Grants { get; }

    public PoolEgressProxy Proxy { get; }

    public PoolEgressAccess Access { get; }

    public static PoolEgressAccess WithoutGates { get; } = new PooledEgressParts(AdvertisedSection()).StartedAccess();

    public static PoolEgressProxyOptions AdvertisedSection() =>
        new() { ListenAddress = "127.0.0.1", Port = 0, AdvertisedHost = EgressProxyRig.AdvertisedHost };

    public static PooledEgressParts NotStarted() => new();

    public static async Task<PooledEgressParts> StartAsync(
        PoolEgressProxyOptions? section = null, IPluginGrantStore? grantStore = null, IServiceScopeFactory? scopes = null, PoolLaunches? launches = null)
    {
        var parts = new PooledEgressParts(section, grantStore, scopes, launches);
        await parts.Proxy.StartAsync(TestContext.Current.CancellationToken);
        return parts;
    }

    public static IServiceScopeFactory EmptyScopes() => new ServiceCollection()
        .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase("egress-parts-" + Guid.NewGuid().ToString("N")))
        .BuildServiceProvider()
        .GetRequiredService<IServiceScopeFactory>();

    private PoolEgressAccess StartedAccess()
    {
        Proxy.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        return Access;
    }

    public ValueTask DisposeAsync() => Proxy.DisposeAsync();
}
