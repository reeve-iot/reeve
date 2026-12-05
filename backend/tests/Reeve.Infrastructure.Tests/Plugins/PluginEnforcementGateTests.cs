using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginEnforcementGateTests
{
    private sealed class StubGrantStore(IReadOnlyCollection<string> codes) : IPluginGrantStore
    {
        public Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?> LoadAsync(
            Guid repositoryId, string pluginTypeId, CancellationToken ct)
            => Task.FromResult<(IReadOnlyCollection<string>, IReadOnlyCollection<string>, IReadOnlyCollection<string>)?>(
                (codes, Array.Empty<string>(), Array.Empty<string>()));
    }

    private static PluginHostServicesFactory BuildFactory(IPluginGrantStore store)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAuditWriter>(Substitute.For<IAuditWriter>());
        var sp = services.BuildServiceProvider();
        return new PluginHostServicesFactory(
            grantStore: store,
            scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
            dataProtectionProvider: new EphemeralDataProtectionProvider(),
            cacheFactory: () => new MemoryCache(new MemoryCacheOptions()),
            subFacadeWiring: new FacadeMapWiring(),
            loggerFactory: NullLoggerFactory.Instance,
            replicaIdentity: new Reeve.Infrastructure.Cluster.ReplicaIdentity(
                envReplicaId: "reeve-backend-0", configuredReplicaId: null),
            knownSecretRegistry: new Reeve.Infrastructure.Observability.KnownSecretRegistry());
    }

    [Fact]
    public async Task Installed_plugin_granted_a_subset_cannot_reach_an_ungranted_capability()
    {
        var store = new StubGrantStore(new[] { PluginPermissions.DevicesRead });
        var requested = new PluginManifestPermissions(
            new[] { PluginPermissions.DevicesRead, PluginPermissions.Cache },
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
        var ctx = new PluginHostServicesContext(
            PluginHostServicesFlow.SteadyState,
            InstanceId: Guid.NewGuid(),
            IdIsPluginInstance: true,
            RepositoryId: Guid.NewGuid(),
            PluginTypeId: "acme.bridge",
            Requested: requested,
            SystemUserId: Guid.NewGuid(),
            Logger: NullLogger.Instance);

        var host = await BuildFactory(store).CreateAsync(ctx);

        host.GrantedPermissions.Should().BeEquivalentTo(new[] { PluginPermissions.DevicesRead });
        host.TryGet<IDeviceReadAccess>().Should().NotBeNull("devices.read was granted");
        host.TryGet<IPluginDistributedCache>().Should().BeNull("cache was requested but the user did not grant it");
        host.Has<IPluginDistributedCache>().Should().BeFalse();
    }

    [Fact]
    public async Task Built_in_plugin_declaring_a_subset_cannot_reach_an_undeclared_capability()
    {
        var requestedDeclaration = new PluginManifestPermissions(
            new[] { PluginPermissions.DevicesRead },
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
        var ctx = new PluginHostServicesContext(
            PluginHostServicesFlow.SteadyState,
            InstanceId: Guid.NewGuid(),
            IdIsPluginInstance: true,
            RepositoryId: Reeve.Domain.Entities.PluginGrant.BundledRepositoryId,
            PluginTypeId: "reeve.builtin",
            Requested: requestedDeclaration,
            SystemUserId: Guid.NewGuid(),
            Logger: NullLogger.Instance);

        var store = new NoGrantStore();
        var host = await BuildFactory(store).CreateAsync(ctx);

        host.GrantedPermissions.Should().BeEquivalentTo(new[] { PluginPermissions.DevicesRead });
        host.TryGet<IDeviceReadAccess>().Should().NotBeNull("devices.read is declared");
        host.TryGet<IPluginDistributedCache>().Should().BeNull("cache was never declared by the built-in factory");
        host.TryGet<IHttpEgress>().Should().BeNull("http.outbound was never declared either");
    }

    private sealed class NoGrantStore : IPluginGrantStore
    {
        public Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?> LoadAsync(
            Guid repositoryId, string pluginTypeId, CancellationToken ct)
            => Task.FromResult<(IReadOnlyCollection<string>, IReadOnlyCollection<string>, IReadOnlyCollection<string>)?>(null);
    }

    private sealed class FacadeMapWiring : ISubFacadeWiring
    {
        public IReadOnlyDictionary<Type, object> Wire(
            IReadOnlyCollection<string> effectiveCodes, PluginDeviceTypeScope effectiveDeviceTypes,
            PluginEgressScope egress, PluginHostServicesContext context)
        {
            var bag = new Dictionary<Type, object>();
            foreach (var code in effectiveCodes)
                if (PluginPermissionFacadeMap.CodeToSubFacade.TryGetValue(code, out var t))
                    bag[t] = Substitute.For(new[] { t }, Array.Empty<object>());
            return bag;
        }
    }
}
