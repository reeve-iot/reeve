using System.Collections.Frozen;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.Workloads.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginTypeRequiresConsentTests
{
    private static readonly Guid Repo = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private const string Sha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static PluginGrant Grant(string pluginTypeId) => new(
        Repo, pluginTypeId, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
        DateTimeOffset.UnixEpoch);

    [Fact]
    public void Asks_for_consent_when_the_type_has_no_grant()
    {
        PluginManagementService.RequiresConsent(new List<PluginGrant>(), Repo, "acme.thermostat")
            .Should().BeTrue();
    }

    [Fact]
    public void Does_not_ask_again_once_a_grant_exists_even_with_zero_instances()
    {
        PluginManagementService.RequiresConsent([Grant("acme.thermostat")], Repo, "acme.thermostat")
            .Should().BeFalse();
    }

    [Fact]
    public void Matches_the_grant_case_blind_and_trimmed()
    {
        PluginManagementService.RequiresConsent([Grant("ACME.Thermostat")], Repo, "  acme.thermostat  ")
            .Should().BeFalse();
    }

    [Fact]
    public void A_grant_from_another_repository_does_not_count()
    {
        var other = new PluginGrant(
            Guid.Parse("22222222-2222-2222-2222-222222222222"), "acme.thermostat",
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), DateTimeOffset.UnixEpoch);
        PluginManagementService.RequiresConsent([other], Repo, "acme.thermostat").Should().BeTrue();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task The_catalog_carries_the_grant_answer(bool seedGrant, bool expected)
    {
        await using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase($"requires-consent-{Guid.NewGuid():N}").Options);
        if (seedGrant)
        {
            db.PluginGrants.Add(new PluginGrant(
                PluginGrant.BundledRepositoryId, "acme.thermostat", Array.Empty<string>(),
                Array.Empty<string>(), Array.Empty<string>(), DateTimeOffset.UnixEpoch));
            await db.SaveChangesAsync();
        }

        var types = await CreateService(db).GetPluginTypesAsync(Guid.NewGuid(), CancellationToken.None);

        types.Should().ContainSingle(t => t.PluginTypeId == "acme.thermostat")
            .Which.RequiresConsent.Should().Be(expected);
    }

    [Fact]
    public async Task A_release_backed_grant_answers_under_the_publishing_repository()
    {
        var publisher = Guid.Parse("33333333-3333-3333-3333-333333333333");
        publisher.Should().NotBe(PluginGrant.BundledRepositoryId, "the sentinel would not discriminate");

        await using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase($"requires-consent-{Guid.NewGuid():N}").Options);

        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), publisher, "1.0.0", DateTimeOffset.UnixEpoch,
            ManifestFor("acme.thermostat", "1.0.0"),
            "https://example.invalid/acme-thermostat-1.0.0.zip", Sha256, isYanked: false, DateTimeOffset.UnixEpoch));
        db.PluginGrants.Add(new PluginGrant(
            publisher, "acme.thermostat", Array.Empty<string>(), Array.Empty<string>(),
            Array.Empty<string>(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var types = await CreateService(db).GetPluginTypesAsync(Guid.NewGuid(), CancellationToken.None);

        types.Should().ContainSingle(t => t.PluginTypeId == "acme.thermostat")
            .Which.RequiresConsent.Should().BeFalse();
    }

    [Fact]
    public async Task A_loaded_type_with_no_record_at_all_is_listed_under_a_pinned_state()
    {
        await using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase($"requires-consent-{Guid.NewGuid():N}").Options);
        var view = Substitute.For<IConfigView<PluginTypeState>>();
        view.TryGet().Returns(new PluginTypeState(new Dictionary<string, PluginTypeEntry>(StringComparer.Ordinal)
        {
            ["other.type"] = new PluginTypeEntry("other.type", null, "1.0.0", null, null),
        }.ToFrozenDictionary(StringComparer.Ordinal)));

        var types = await CreateService(db, view).GetPluginTypesAsync(Guid.NewGuid(), CancellationToken.None);

        types.Should().ContainSingle(t => t.PluginTypeId == "acme.thermostat");
    }

    [Fact]
    public async Task A_pooled_type_with_a_start_step_is_listed_as_supporting_the_config_flow() =>
        (await ListedPooledTypeAsync(supportsConfigFlow: true)).SupportsConfigFlow.Should().BeTrue();

    [Fact]
    public async Task A_pooled_type_without_a_start_step_is_listed_without_the_config_flow() =>
        (await ListedPooledTypeAsync(supportsConfigFlow: false)).SupportsConfigFlow.Should().BeFalse();

    [Fact]
    public async Task A_pooled_type_answers_its_pool_and_another_type_none()
    {
        await using var rig = await PooledRig.StartAsync();
        rig.Assignments.Assign(PooledRig.FixtureTypeId, "edge");
        await using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase($"requires-consent-{Guid.NewGuid():N}").Options);

        var pooled = await CreateService(db, factory: rig.FactoryOf(rig.Descriptor)).GetPluginTypesAsync(Guid.NewGuid(), CancellationToken.None);
        var native = await CreateService(db).GetPluginTypesAsync(Guid.NewGuid(), CancellationToken.None);

        pooled.Single(type => type.PluginTypeId == PooledRig.FixtureTypeId).PoolId.Should().Be("edge");
        native.Single(type => type.PluginTypeId == "acme.thermostat").PoolId.Should().BeNull();
    }

    private static async Task<PluginTypeResponse> ListedPooledTypeAsync(bool supportsConfigFlow)
    {
        await using var rig = await PooledRig.StartAsync();
        var descriptor = rig.Descriptor with { Factory = rig.Descriptor.Factory! with { SupportsConfigFlow = supportsConfigFlow } };
        await using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase($"requires-consent-{Guid.NewGuid():N}").Options);

        var types = await CreateService(db, factory: rig.FactoryOf(descriptor)).GetPluginTypesAsync(Guid.NewGuid(), CancellationToken.None);

        return types.Single(type => type.PluginTypeId == PooledRig.FixtureTypeId);
    }

    private static string ManifestFor(string pluginTypeId, string version) =>
        $$"""
        {
          "pluginTypeId": "{{pluginTypeId}}",
          "version": "{{version}}",
          "displayName": "Acme Thermostat",
          "dllAssetName": "Acme.Thermostat.dll",
          "sha256": "{{Sha256}}"
        }
        """;

    private static PluginManagementService CreateService(ReeveDbContext db, IConfigView<PluginTypeState>? stateView = null, IPluginFactory? factory = null)
    {
        if (factory is null)
        {
            var stub = Substitute.For<IPluginFactory>();
            stub.PluginTypeId.Returns("acme.thermostat");
            stub.DisplayName.Returns("Acme Thermostat");
            stub.Description.Returns("Stub for consent wiring tests.");
            stub.Category.Returns(PluginCategory.Input);
            stub.ConfigurationSchema.Returns(Array.Empty<PluginConfigField>());
            factory = stub;
        }

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);

        return new PluginManagementService(
            db,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            new PluginRegistry(
                new Dictionary<string, IPluginFactory> { [factory.PluginTypeId] = factory },
                new DiscoveryMatcherIndex([])),
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<IPluginAssemblyChangeStore>(),
            Substitute.For<IAuditWriter>(),
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
                db,
                DataProtectionProvider.Create(nameof(PluginTypeRequiresConsentTests)),
                NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<IAuthorizationService>(),
            clock,
            new StaticOptionsMonitor<PluginsOptions>(new PluginsOptions()),
            HostModuleStore.ConsentStore(db),
            HostModuleStore.InstanceRepository(db),
            HostModuleStore.Context(db),
            replicaIdentity: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            pluginTypeStateView: stateView,
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            distributedLockProvider: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            pluginHealthView: TestPluginHealth.Local(Substitute.For<IPluginInstanceManager>()),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Flows.IPluginFlows>());
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
