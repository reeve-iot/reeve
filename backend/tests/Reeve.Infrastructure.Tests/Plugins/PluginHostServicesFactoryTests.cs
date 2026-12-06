using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginHostServicesFactoryTests
{
    private const string ThisReplica = "reeve-backend-2";

    private sealed class StubGrantStore : IPluginGrantStore
    {
        public IReadOnlyCollection<string> Codes = Array.Empty<string>();
        public IReadOnlyCollection<string> Types = Array.Empty<string>();
        public IReadOnlyCollection<string> Hosts = Array.Empty<string>();
        public bool Returns { get; set; } = true;

        public Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?> LoadAsync(
            Guid repositoryId, string pluginTypeId, CancellationToken ct)
            => Task.FromResult(Returns
                ? ((IReadOnlyCollection<string>, IReadOnlyCollection<string>, IReadOnlyCollection<string>)?)(Codes, Types, Hosts)
                : null);
    }

    private static (PluginHostServicesFactory Factory, StubGrantStore Store) Build()
    {
        var (factory, store, _) = BuildWithWiring();
        return (factory, store);
    }

    private static (PluginHostServicesFactory Factory, StubGrantStore Store, RecordingSubFacadeWiring Wiring) BuildWithWiring()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAuditWriter>(Substitute.For<IAuditWriter>());
        var sp = services.BuildServiceProvider();
        var store = new StubGrantStore();
        var wiring = new RecordingSubFacadeWiring();
        var factory = new PluginHostServicesFactory(
            grantStore: store,
            scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
            dataProtectionProvider: new EphemeralDataProtectionProvider(),
            cacheFactory: () => new MemoryCache(new MemoryCacheOptions()),
            subFacadeWiring: wiring,
            loggerFactory: NullLoggerFactory.Instance,
            replicaIdentity: new ReplicaIdentity(envReplicaId: ThisReplica, configuredReplicaId: null),
            knownSecretRegistry: new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        return (factory, store, wiring);
    }

    private static PluginManifestPermissions Requested(params string[] codes)
        => new(codes, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    private static PluginManifestPermissions RequestedTypes(string[] codes, params string[] deviceTypes)
        => new(codes, Array.Empty<string>(), deviceTypes, Array.Empty<string>());

    private static PluginManifestPermissions RequestedHosts(string[] codes, params string[] hosts)
        => new(codes, Array.Empty<string>(), Array.Empty<string>(), hosts);

    private static PluginHostServicesContext Ctx(PluginHostServicesFlow flow, PluginManifestPermissions requested)
        => new(flow, InstanceId: Guid.NewGuid(), IdIsPluginInstance: true, RepositoryId: Guid.NewGuid(),
               PluginTypeId: "acme.thermostat", Requested: requested,
               SystemUserId: Guid.NewGuid(), Logger: NullLogger.Instance);

    private static PluginHostServicesContext CtxBuiltOn(Reeve.Cluster.IGeneration builtOn, Guid repositoryId, PluginManifestPermissions requested)
        => new(PluginHostServicesFlow.SteadyState, InstanceId: Guid.NewGuid(), IdIsPluginInstance: true, RepositoryId: repositoryId,
               PluginTypeId: "acme.thermostat", Requested: requested,
               SystemUserId: Guid.NewGuid(), Logger: NullLogger.Instance, BuiltOn: builtOn);

    [Fact]
    public async Task A_build_on_a_generation_takes_its_grant_from_that_generation_and_not_from_the_table()
    {
        var (factory, store) = Build();
        store.Codes = new[] { PluginPermissions.DevicesRead, PluginPermissions.Cache };
        var repositoryId = Guid.NewGuid();
        var generations = new FakeGenerationStore();
        var builtOn = generations.Publish((PluginGrantConvergence.AggregateType, PluginGrantState.Build(
            [new PluginGrant(repositoryId, "acme.thermostat", new[] { PluginPermissions.DevicesRead }, [], [], DateTimeOffset.UtcNow)], null)));

        var host = await factory.CreateAsync(CtxBuiltOn(builtOn, repositoryId, Requested(PluginPermissions.DevicesRead, PluginPermissions.Cache)));

        host.GrantedPermissions.Should().BeEquivalentTo(new[] { PluginPermissions.DevicesRead },
            "a build is judged against the generation it began on, so it must be made from that generation");
        host.Has<IPluginDistributedCache>().Should().BeFalse();
    }

    [Fact]
    public async Task A_build_on_a_generation_that_holds_no_grant_row_resolves_as_no_row()
    {
        var (factory, store) = Build();
        store.Codes = new[] { PluginPermissions.DevicesRead };
        var generations = new FakeGenerationStore();
        var builtOn = generations.Publish((PluginGrantConvergence.AggregateType, PluginGrantState.Build([], null)));

        var host = await factory.CreateAsync(CtxBuiltOn(builtOn, Guid.NewGuid(), Requested(PluginPermissions.DevicesRead)));

        host.GrantedPermissions.Should().BeEmpty("a third-party type with no row in the generation has been granted nothing yet");
    }

    [Fact]
    public async Task SteadyState_uses_granted_intersect_requested()
    {
        var (factory, store) = Build();
        store.Codes = new[] { PluginPermissions.DevicesRead, PluginPermissions.Cache };
        var requested = Requested(PluginPermissions.DevicesRead);

        var host = await factory.CreateAsync(Ctx(PluginHostServicesFlow.SteadyState, requested));

        host.GrantedPermissions.Should().BeEquivalentTo(new[] { PluginPermissions.DevicesRead },
            "granted is clamped to the current manifest's requested set");
        host.Has<IDeviceReadAccess>().Should().BeTrue();
        host.Has<IPluginDistributedCache>().Should().BeFalse("cache was stored but no longer requested, so it wires nothing");
    }

    [Fact]
    public async Task A_stored_grant_that_holds_an_unknown_code_wires_only_what_is_requested()
    {
        var (factory, store) = Build();
        store.Codes = new[] { PluginPermissions.DevicesRead, "unknown.code", PluginPermissions.HttpOutbound };
        store.Hosts = new[] { "api.example" };
        var requested = RequestedHosts([PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound], "api.example");

        var host = await factory.CreateAsync(Ctx(PluginHostServicesFlow.SteadyState, requested));

        host.GrantedPermissions.Should().BeEquivalentTo(new[] { PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound });
        host.Has<IHttpEgress>().Should().BeTrue();
    }

    [Fact]
    public async Task A_stored_grant_that_still_lists_mqtt_outbound_grants_only_what_is_requested()
    {
        var (factory, store) = Build();
        store.Codes = new[] { "mqtt.outbound", PluginPermissions.DevicesRead };
        store.Hosts = new[] { "broker.local" };
        var requested = RequestedTypes(new[] { PluginPermissions.DevicesRead });

        var host = await factory.CreateAsync(Ctx(PluginHostServicesFlow.SteadyState, requested));

        host.GrantedPermissions.Should().Equal(PluginPermissions.DevicesRead);
        host.Has<IHttpEgress>().Should().BeFalse();
    }

    [Fact]
    public async Task SteadyState_specific_requested_types_narrowed_to_empty_denies_all_other_devices()
    {
        var (factory, store) = Build();
        store.Codes = new[] { PluginPermissions.DevicesRead };
        store.Types = Array.Empty<string>();
        var requested = RequestedTypes(new[] { PluginPermissions.DevicesRead }, "Climate", "Lock");

        var host = await factory.CreateAsync(Ctx(PluginHostServicesFlow.SteadyState, requested));

        host.GrantedDeviceTypes.IsAllTypes.Should().BeFalse(
            "an empty granted subset of a NON-EMPTY requested set must NOT collapse to the all-types sentinel (fail-open)");
        host.GrantedDeviceTypes.Admits("climate").Should().BeFalse("no cross-plugin type granted → deny every OTHER device");
        host.GrantedDeviceTypes.Admits("lock").Should().BeFalse();
        host.GrantedDeviceTypes.Should().BeSameAs(PluginDeviceTypeScope.NoTypes);
    }

    [Fact]
    public async Task SteadyState_empty_requested_types_still_means_all_types()
    {
        var (factory, store) = Build();
        store.Codes = new[] { PluginPermissions.DevicesRead };
        store.Types = Array.Empty<string>();
        var requested = RequestedTypes(new[] { PluginPermissions.DevicesRead });

        var host = await factory.CreateAsync(Ctx(PluginHostServicesFlow.SteadyState, requested));

        host.GrantedDeviceTypes.IsAllTypes.Should().BeTrue("an ABSENT requested device-type set is the all-types sentinel");
        host.GrantedDeviceTypes.Admits("climate").Should().BeTrue();
    }

    [Fact]
    public async Task SteadyState_specific_requested_types_narrowed_to_subset_admits_only_that_subset()
    {
        var (factory, store) = Build();
        store.Codes = new[] { PluginPermissions.DevicesRead };
        store.Types = new[] { "Climate" };
        var requested = RequestedTypes(new[] { PluginPermissions.DevicesRead }, "Climate", "Lock");

        var host = await factory.CreateAsync(Ctx(PluginHostServicesFlow.SteadyState, requested));

        host.GrantedDeviceTypes.Admits("climate").Should().BeTrue();
        host.GrantedDeviceTypes.Admits("lock").Should().BeFalse("Lock was requested but not granted");
    }

    [Fact]
    public async Task ConfigFlow_uses_requested_because_there_is_no_grant_row_yet()
    {
        var (factory, store) = Build();
        store.Codes = Array.Empty<string>();
        var requested = Requested(PluginPermissions.HttpOutbound, PluginPermissions.Settings);

        var host = await factory.CreateAsync(Ctx(PluginHostServicesFlow.ConfigFlow, requested));

        host.GrantedPermissions.Should().BeEquivalentTo(new[]
            { PluginPermissions.HttpOutbound, PluginPermissions.Settings },
            "config flow runs at the requested max while the user is consenting");
        host.Has<IHttpEgress>().Should().BeTrue();
        host.Has<ISettingsStoreAccess>().Should().BeTrue();
    }

    [Fact]
    public async Task A_granted_but_unrequested_code_wires_no_subfacade()
    {
        var (factory, store) = Build();
        store.Codes = new[] { PluginPermissions.Cache };
        var requested = Requested(PluginPermissions.DevicesRead);

        var host = await factory.CreateAsync(Ctx(PluginHostServicesFlow.SteadyState, requested));

        host.Has<IPluginDistributedCache>().Should().BeFalse();
        host.TryGet<IPluginDistributedCache>().Should().BeNull();
    }

    [Fact]
    public async Task Each_granted_code_makes_exactly_its_subfacade_present()
    {
        var (factory, store) = Build();
        store.Codes = new[] { PluginPermissions.DevicesControl };
        var requested = Requested(PluginPermissions.DevicesControl);

        var host = await factory.CreateAsync(Ctx(PluginHostServicesFlow.SteadyState, requested));

        host.Has<IDeviceControlAccess>().Should().BeTrue();
        host.Has<IDeviceReadAccess>().Should().BeFalse("control does not imply read in the bag");
    }

    [Fact]
    public async Task First_party_bundled_with_no_grant_row_uses_requested_verbatim()
    {
        var (factory, store) = Build();
        store.Returns = false;
        var requested = Requested(PluginPermissions.DevicesControl, PluginPermissions.Settings);

        var ctx = new PluginHostServicesContext(
            PluginHostServicesFlow.SteadyState, InstanceId: Guid.NewGuid(), IdIsPluginInstance: true,
            RepositoryId: PluginGrant.BundledRepositoryId, PluginTypeId: "reeve.example",
            Requested: requested, SystemUserId: Guid.NewGuid(), Logger: NullLogger.Instance);

        var host = await factory.CreateAsync(ctx);

        host.GrantedPermissions.Should().BeEquivalentTo(new[]
            { PluginPermissions.DevicesControl, PluginPermissions.Settings },
            "a bundled/first-party plugin with no grant row runs at its requested set");
        host.Has<IDeviceControlAccess>().Should().BeTrue();
        host.Has<ISettingsStoreAccess>().Should().BeTrue();
    }

    [Fact]
    public async Task A_NON_bundled_plugin_with_no_grant_row_gets_nothing()
    {
        var (factory, store) = Build();
        store.Returns = false;
        var requested = Requested(PluginPermissions.DevicesControl);

        var ctx = new PluginHostServicesContext(
            PluginHostServicesFlow.SteadyState, InstanceId: Guid.NewGuid(), IdIsPluginInstance: true,
            RepositoryId: Guid.NewGuid(), PluginTypeId: "acme.thermostat",
            Requested: requested, SystemUserId: Guid.NewGuid(), Logger: NullLogger.Instance);

        var host = await factory.CreateAsync(ctx);

        host.GrantedPermissions.Should().BeEmpty(
            "a normally-installed plugin with no recorded consent gets nothing — only the bundled sentinel " +
            "short-circuits to requested (removing the RepositoryId guard turns this case green-when-it-should-be-empty)");
        host.Has<IDeviceControlAccess>().Should().BeFalse();
    }

    [Fact]
    public async Task ReplicaId_names_the_replica_and_not_the_plugin_instance()
    {
        var (factory, _) = Build();
        var requested = Requested(PluginPermissions.DevicesRead);

        var first = await factory.CreateAsync(Ctx(PluginHostServicesFlow.SteadyState, requested));
        var second = await factory.CreateAsync(Ctx(PluginHostServicesFlow.SteadyState, requested));

        first.ReplicaId.Should().Be(second.ReplicaId);
        first.ReplicaId.Should().Be(ThisReplica, "the facade reports the host's own IReplicaIdentity");
    }

    [Fact]
    public void Every_permission_code_maps_to_exactly_one_subfacade()
    {
        var mapped = PluginPermissionFacadeMap.CodeToSubFacade.Keys.ToHashSet(StringComparer.Ordinal);
        var facadeCodes = PluginPermissions.All
            .Where(c => !PluginPermissionFacadeMap.NonFacadeCodes.Contains(c))
            .ToHashSet(StringComparer.Ordinal);

        mapped.Should().BeEquivalentTo(facadeCodes,
            "the factory wiring map must cover every facade-backed PluginPermissions code exactly — no unmapped " +
            "code (would silently grant nothing) and no stale extra code (would wire a non-existent capability)");

        PluginPermissionFacadeMap.CodeToSubFacade.Values.Distinct().Should()
            .HaveCount(PluginPermissionFacadeMap.CodeToSubFacade.Count,
            "each code maps to a DISTINCT sub-interface (no two codes share one bag key)");
    }

    private sealed class RecordingSubFacadeWiring : ISubFacadeWiring
    {
        public PluginEgressScope? LastHosts { get; private set; }

        public IReadOnlyDictionary<Type, object> Wire(
            IReadOnlyCollection<string> effectiveCodes, PluginDeviceTypeScope effectiveDeviceTypes,
            PluginEgressScope egress, PluginHostServicesContext context)
        {
            LastHosts = egress;
            var bag = new Dictionary<Type, object>();
            foreach (var code in effectiveCodes)
                if (PluginPermissionFacadeMap.CodeToSubFacade.TryGetValue(code, out var t))
                    bag[t] = Substitute.For(new[] { t }, Array.Empty<object>());
            return bag;
        }
    }

    [Fact]
    public async Task SteadyState_clamps_stored_hosts_to_requested()
    {
        var (factory, store, wiring) = BuildWithWiring();
        store.Codes = new[] { PluginPermissions.HttpOutbound };
        store.Hosts = new[] { "api.spotify.com", "evil.example.com" };
        var requested = RequestedHosts(new[] { PluginPermissions.HttpOutbound }, "api.spotify.com");
        await factory.CreateAsync(Ctx(PluginHostServicesFlow.SteadyState, requested));
        wiring.LastHosts!.AllowAnyHost.Should().BeFalse();
        wiring.LastHosts!.Admits("api.spotify.com", 443).Should().BeTrue();
        wiring.LastHosts!.Admits("evil.example.com", 443).Should().BeFalse();
        wiring.LastHosts!.Entries.Should().NotBeEmpty().And.OnlyContain(entry => entry.Origin == PluginEgressEntryOrigin.Fixed);
    }

    [Fact]
    public async Task SteadyState_empty_stored_hosts_denies_all_egress()
    {
        var (factory, store, wiring) = BuildWithWiring();
        store.Codes = new[] { PluginPermissions.HttpOutbound };
        store.Hosts = Array.Empty<string>();
        var requested = RequestedHosts(new[] { PluginPermissions.HttpOutbound }, "api.spotify.com");
        await factory.CreateAsync(Ctx(PluginHostServicesFlow.SteadyState, requested));
        wiring.LastHosts!.Entries.Should().BeEmpty();
        wiring.LastHosts.Should().BeSameAs(PluginEgressScope.DenyAll);
    }

    [Fact]
    public async Task SteadyState_star_survives_clamp_only_when_in_both()
    {
        var (factory, store, wiring) = BuildWithWiring();
        store.Codes = new[] { PluginPermissions.HttpOutbound };
        store.Hosts = new[] { "*" };
        var requested = RequestedHosts(new[] { PluginPermissions.HttpOutbound }, "*");
        await factory.CreateAsync(Ctx(PluginHostServicesFlow.SteadyState, requested));
        wiring.LastHosts!.AllowAnyHost.Should().BeTrue();
    }

    [Fact]
    public async Task ConfigFlow_runs_at_requested_hosts_no_grant_row()
    {
        var (factory, store, wiring) = BuildWithWiring();
        var requested = RequestedHosts(new[] { PluginPermissions.HttpOutbound }, "api.spotify.com", "*.spotify.com");
        await factory.CreateAsync(Ctx(PluginHostServicesFlow.ConfigFlow, requested));
        wiring.LastHosts!.Admits("api.spotify.com", 443).Should().BeTrue();
        wiring.LastHosts!.Admits("accounts.spotify.com", 443).Should().BeTrue();
        wiring.LastHosts!.Admits("evil.example.com", 443).Should().BeFalse();
    }
}
