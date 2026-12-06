using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginBaselineIsolationTests
{
    private static PluginHostServicesFactory BuildFactory(IMemoryCache diSingletonCache, out IServiceProvider sp)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAuditWriter>(NSubstitute.Substitute.For<IAuditWriter>());
        services.AddSingleton(diSingletonCache);
        sp = services.BuildServiceProvider();
        return new PluginHostServicesFactory(
            grantStore: new NoGrantStore(),
            scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
            dataProtectionProvider: new EphemeralDataProtectionProvider(),
            cacheFactory: () => new MemoryCache(new MemoryCacheOptions()),
            subFacadeWiring: new EmptyWiring(),
            loggerFactory: NullLoggerFactory.Instance,
            replicaIdentity: new ReplicaIdentity(envReplicaId: "reeve-backend-0", configuredReplicaId: null),
            knownSecretRegistry: new Reeve.Infrastructure.Observability.KnownSecretRegistry());
    }

    private static PluginHostServicesContext Ctx()
        => new(PluginHostServicesFlow.SteadyState, InstanceId: Guid.NewGuid(), IdIsPluginInstance: true, RepositoryId: Guid.NewGuid(),
               PluginTypeId: "acme.thermostat",
               Requested: new PluginManifestPermissions(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
               SystemUserId: Guid.NewGuid(), Logger: NullLogger.Instance);

    [Fact]
    public async Task The_plugin_cache_is_not_the_DI_singleton()
    {
        var diCache = new MemoryCache(new MemoryCacheOptions());
        var factory = BuildFactory(diCache, out _);

        var host = await factory.CreateAsync(Ctx());

        host.Cache.Should().NotBeSameAs(diCache, "host auth-challenge material must not be in a plugin-reachable cache");
    }

    [Fact]
    public async Task Two_instances_get_distinct_caches()
    {
        var factory = BuildFactory(new MemoryCache(new MemoryCacheOptions()), out _);
        var a = await factory.CreateAsync(Ctx());
        var b = await factory.CreateAsync(Ctx());
        a.Cache.Should().NotBeSameAs(b.Cache);
    }

    [Fact]
    public async Task A_sibling_instances_protected_blob_is_unrecoverable()
    {
        var provider = new EphemeralDataProtectionProvider();
        var services = new ServiceCollection();
        services.AddSingleton<IAuditWriter>(NSubstitute.Substitute.For<IAuditWriter>());
        var sp = services.BuildServiceProvider();
        var factory = new PluginHostServicesFactory(
            new NoGrantStore(), sp.GetRequiredService<IServiceScopeFactory>(), provider,
            () => new MemoryCache(new MemoryCacheOptions()), new EmptyWiring(), NullLoggerFactory.Instance,
            new ReplicaIdentity(envReplicaId: "reeve-backend-0", configuredReplicaId: null),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        var a = await factory.CreateAsync(Ctx());
        var b = await factory.CreateAsync(Ctx());

        var blob = a.DataProtector.Protect(System.Text.Encoding.UTF8.GetBytes("a-secret"));
        var act = () => b.DataProtector.Unprotect(blob);
        act.Should().Throw<System.Security.Cryptography.CryptographicException>();
    }

    private sealed class NoGrantStore : IPluginGrantStore
    {
        public Task<(IReadOnlyCollection<string>, IReadOnlyCollection<string>, IReadOnlyCollection<string>)?> LoadAsync(Guid r, string p, CancellationToken ct)
            => Task.FromResult<(IReadOnlyCollection<string>, IReadOnlyCollection<string>, IReadOnlyCollection<string>)?>(null);
    }
    private sealed class EmptyWiring : ISubFacadeWiring
    {
        public IReadOnlyDictionary<Type, object> Wire(IReadOnlyCollection<string> c, PluginDeviceTypeScope t,
            PluginEgressScope egress, PluginHostServicesContext ctx)
            => new Dictionary<Type, object>();
    }
}
