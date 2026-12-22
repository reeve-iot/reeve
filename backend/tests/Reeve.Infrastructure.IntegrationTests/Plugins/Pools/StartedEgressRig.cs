using Microsoft.AspNetCore.DataProtection;
using NSubstitute;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

internal static class StartedEgressRig
{
    internal static StartedEgress NewStartedEgress(IServiceScopeFactory scopes) => new(scopes);

    internal sealed class StartedEgress : IAsyncDisposable
    {
        private readonly PoolEgressProxy proxy;

        public StartedEgress(IServiceScopeFactory scopes)
        {
            (Access, proxy) = Build(scopes);
        }

        public PoolEgressAccess Access { get; }

        public ValueTask DisposeAsync() => proxy.DisposeAsync();
    }

    private static (PoolEgressAccess Access, PoolEgressProxy Proxy) Build(IServiceScopeFactory scopes)
    {
        var options = Options.Create(new SsrfGuardOptions());
        var grants = new PoolEgressGrants(NullLogger<PoolEgressGrants>.Instance);
        var guard = new SsrfGuard(options, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None);
        var instances = new PoolInstanceCredentials(new EphemeralDataProtectionProvider(), static () => throw new NotSupportedException(), grants);
        var proxy = new PoolEgressProxy(
            grants, instances, guard, options,
            Options.Create(new PluginPoolsOptions { EgressProxy = new PoolEgressProxyOptions { ListenAddress = "127.0.0.1", Port = 0, AdvertisedHost = "127.0.0.1" } }),
            TimeProvider.System, NullLogger<PoolEgressProxy>.Instance);
        proxy.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        return (new PoolEgressAccess(grants, instances, proxy, options, Substitute.For<IPluginGrantStore>(), scopes), proxy);
    }
}
