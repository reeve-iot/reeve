using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class NativeHotInstallTypeVisibilityTests
{
    private const string FixtureTypeId = "config-schema-fixture";
    private const string FixtureDll = "Reeve.Plugins.ConfigSchemaFixture.dll";

    private readonly IAuthorizationService authorizationService = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager pluginInstanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly IPluginAssemblyChangeStore assemblyChangeStore = Substitute.For<IPluginAssemblyChangeStore>();
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly ISystemClock systemClock = Substitute.For<ISystemClock>();
    private readonly Guid actorUserId = Guid.NewGuid();

    public NativeHotInstallTypeVisibilityTests()
    {
        systemClock.UtcNow.Returns(new DateTimeOffset(2026, 7, 31, 0, 0, 0, TimeSpan.Zero));
        pluginInstanceManager.GetHealth(Arg.Any<Guid>())
            .Returns(new PluginHealthReport(PluginHealthStatus.Unknown, null, DateTimeOffset.UtcNow));
        pluginInstanceManager.GetHealthSnapshot(Arg.Any<Guid>())
            .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Unknown, null, null, 0, null, null, null));
    }

    [Fact]
    public async Task Native_hot_install_makes_the_type_visible_to_GetPluginTypesAsync_without_a_restart()
    {
        if (!FixtureIsBuilt()) return;

        var (service, registry, registrar, installDir) = CreateHarness(
            nameof(Native_hot_install_makes_the_type_visible_to_GetPluginTypesAsync_without_a_restart));

        var before = await service.GetPluginTypesAsync(actorUserId, CancellationToken.None);
        before.Should().NotContain(t => t.PluginTypeId == FixtureTypeId,
            "the pre-fix state: a freshly installed native type is absent from the catalogue");

        var outcome = await registrar.RegisterFromDirectoryAsync(installDir, null, CancellationToken.None);

        outcome.Registered.Should().BeTrue(
            "the on-disk install directory passes the same gate chain PluginLoader runs at boot; decline reason was: {0}",
            outcome.DeclineReason ?? "(none)");
        registry.IsLoaded(FixtureTypeId).Should().BeTrue();

        var after = await service.GetPluginTypesAsync(actorUserId, CancellationToken.None);
        after.Should().ContainSingle(t => t.PluginTypeId == FixtureTypeId,
            "a hot-installed native type must be visible to GET /api/plugins/types without a restart");
    }

    [Fact]
    public async Task Hot_registered_native_type_carries_its_configuration_field_schema()
    {
        if (!FixtureIsBuilt()) return;

        var (service, _, registrar, installDir) = CreateHarness(
            nameof(Hot_registered_native_type_carries_its_configuration_field_schema));

        (await registrar.RegisterFromDirectoryAsync(installDir, null, CancellationToken.None)).Registered.Should().BeTrue();

        var types = await service.GetPluginTypesAsync(actorUserId, CancellationToken.None);

        var type = types.Single(t => t.PluginTypeId == FixtureTypeId);
        type.DisplayName.Should().Be("Config Schema Fixture");
        type.ConfigurationSchema.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new
            {
                Name = "host",
                Label = "Host",
                Required = true,
            }, "the configuration form the operator could not reach is built from this schema");
    }

    [Fact]
    public async Task Type_becomes_visible_even_though_no_instance_is_running()
    {
        if (!FixtureIsBuilt()) return;

        var (service, _, registrar, installDir) = CreateHarness(
            nameof(Type_becomes_visible_even_though_no_instance_is_running));

        pluginInstanceManager.GetRunningInstanceIds(Arg.Any<string>()).Returns([]);

        (await registrar.RegisterFromDirectoryAsync(installDir, null, CancellationToken.None)).Registered.Should().BeTrue();

        var types = await service.GetPluginTypesAsync(actorUserId, CancellationToken.None);
        types.Should().Contain(t => t.PluginTypeId == FixtureTypeId);
        types.Single(t => t.PluginTypeId == FixtureTypeId).InstanceCount.Should().Be(0);
    }

    [Fact]
    public async Task Native_update_replaces_an_already_registered_native_type()
    {
        if (!FixtureIsBuilt()) return;

        var (service, registry, registrar, installDir) = CreateHarness(
            nameof(Native_update_replaces_an_already_registered_native_type));

        (await registrar.RegisterFromDirectoryAsync(installDir, null, CancellationToken.None)).Registered.Should().BeTrue();
        var firstFactory = registry.Find(FixtureTypeId);
        firstFactory.Should().NotBeNull();

        var updateDir = CreateInstallDir(version: "2.0.0");
        var second = await registrar.RegisterFromDirectoryAsync(updateDir, null, CancellationToken.None);

        second.Registered.Should().BeTrue(
            "a native UPDATE must take over its own type id; refusing would leave the registry stale until a restart. Decline reason was: {0}",
            second.DeclineReason ?? "(none)");
        registry.Find(FixtureTypeId).Should().NotBeSameAs(firstFactory,
            "the replacement must be the factory loaded from the NEW version directory, not the incumbent");

        var types = await service.GetPluginTypesAsync(actorUserId, CancellationToken.None);
        types.Should().ContainSingle(t => t.PluginTypeId == FixtureTypeId,
            "an update must replace the registration, never duplicate the type in the catalogue");
    }

    [Fact]
    public async Task A_manifest_without_a_declaration_is_declined_and_repeats_on_boot()
    {
        if (!FixtureIsBuilt()) return;

        var (_, registry, registrar, _) = CreateHarness(
            nameof(A_manifest_without_a_declaration_is_declined_and_repeats_on_boot));
        var undeclaredDir = CreateInstallDir(version: "1.0.0", declared: false);

        var outcome = await registrar.RegisterFromDirectoryAsync(undeclaredDir, "1.0.0", CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        outcome.DeclineReason.Should().Be("declaration_missing");
        outcome.Result.Should().Be(new CallResult.Failed("declaration_missing", "1.0.0") { RepeatsOnBoot = true });
        registry.IsLoaded(FixtureTypeId).Should().BeFalse();
    }

    [Fact]
    public async Task A_manifest_whose_entry_dll_is_missing_is_declined_without_throwing()
    {
        var (_, registry, registrar, _) = CreateHarness(
            nameof(A_manifest_whose_entry_dll_is_missing_is_declined_without_throwing));

        var emptyDir = Path.Combine(CreateTempRoot(), Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(emptyDir);
        File.WriteAllText(
            Path.Combine(emptyDir, "reeve-plugin.json"),
            DeclaredManifests.Of(Path.Combine(FixtureOutputDir(), FixtureDll), FixtureTypeId).ToJsonString());

        var act = () => registrar.RegisterFromDirectoryAsync(emptyDir, null, CancellationToken.None);

        await act.Should().NotThrowAsync();
        (await act()).DeclineReason.Should().Be("entry_dll_missing");
        registry.IsLoaded(FixtureTypeId).Should().BeFalse();
    }

    [Fact]
    public async Task A_wasm_manifest_is_declined_by_the_native_registrar()
    {
        var (_, _, registrar, _) = CreateHarness(nameof(A_wasm_manifest_is_declined_by_the_native_registrar));

        var wasmDir = Path.Combine(CreateTempRoot(), Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(wasmDir);
        File.WriteAllText(Path.Combine(wasmDir, "module.wasm"), "\0asm-not-really");
        File.WriteAllText(Path.Combine(wasmDir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{FixtureTypeId}}",
              "version": "1.0.0",
              "displayName": "Wasm thing",
              "loader": "wasm",
              "moduleAssetName": "module.wasm",
              "abiVersion": "1.0.0",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);

        (await registrar.RegisterFromDirectoryAsync(wasmDir, null, CancellationToken.None)).DeclineReason.Should().Be("not_native");
    }

    private (PluginManagementService Service, PluginRegistry Registry, INativePluginTypeRegistrar Registrar, string InstallDir)
        CreateHarness(string testName)
    {
        var db = TestDbContextFactory.Create(testName);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(),
            new DiscoveryMatcherIndex([]),
            instancelessPluginTypeIds: null, logger: NullLogger<PluginRegistry>.Instance, timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(Reeve.Infrastructure.Persistence.ReeveDbContext)).Returns((object?)null);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        var loader = new PluginLoader(
            NullLogger<PluginLoader>.Instance,
            scopeFactory,
            Options.Create(new PluginsOptions()),
            Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(scopeFactory));

        var runtimeRecords = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create();
        var ledger = new Reeve.Infrastructure.Plugins.Runtime.NativeBootLedger();
        var blocks = new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], []);
        var slots = new Reeve.Tests.Shared.Fakes.FakeAlertSubscriberSlots();
        var registrar = new NativeRegistrar(
            new Reeve.Infrastructure.Plugins.Catalogue.NativePluginCatalogue(
                loader, NullLogger<PluginLoader>.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current, new PluginsOptions()),
            Reeve.Tests.Shared.InertPooledFactories.Create(),
            registry, NullLogger<NativeRegistrar>.Instance, new Reeve.Tests.Shared.Fakes.FakeTargetableTypes(), runtimeRecords: runtimeRecords, bootLedger: ledger, blockRegistry: blocks, alertSubscribers: slots,
            pooledParts: Reeve.Tests.Shared.InertPartsRegistrar.Create(blocks, ledger, runtimeRecords, slots), verification: Reeve.Tests.Shared.InertTypeVerification.Instance);

        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            db,
            TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance);
        var service = new PluginManagementService(
            db,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            registry,
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            pluginInstanceManager,
            assemblyChangeStore,
            auditWriter,
            settingsStore,
            authorizationService,
            systemClock,
            new StaticOptionsMonitor<PluginsOptions>(new PluginsOptions()),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            Reeve.Workloads.Testing.HostModuleStore.InstanceRepository(db),
            Reeve.Workloads.Testing.HostModuleStore.Context(db),
            replicaIdentity: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            distributedLockProvider: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            pluginHealthView: TestPluginHealth.Local(pluginInstanceManager),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: TestPluginFlows.InProcess(pluginInstanceManager));

        return (service, registry, registrar, CreateInstallDir());
    }

    private static string CreateInstallDir(string version = "1.0.0", bool declared = true)
    {
        var installDir = Path.Combine(CreateTempRoot(), Guid.NewGuid().ToString("D"), version);
        Directory.CreateDirectory(installDir);
        foreach (var dll in Directory.GetFiles(FixtureOutputDir(), "*.dll"))
        {
            File.Copy(dll, Path.Combine(installDir, Path.GetFileName(dll)), overwrite: true);
        }
        var manifest = DeclaredManifests.Of(Path.Combine(installDir, FixtureDll), FixtureTypeId, version);
        if (!declared)
            manifest.Remove(Reeve.PluginHost.Protocol.Plugins.Declarations.PluginDeclarationSchema.Member);
        File.WriteAllText(Path.Combine(installDir, "reeve-plugin.json"), manifest.ToJsonString());
        return installDir;
    }

    private static string CreateTempRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), "NativeHotInstall_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string FixtureOutputDir()
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithConfigSchema", "bin", config, TestBuildOutput.FixtureTargetFramework));
    }

    private static bool FixtureIsBuilt() =>
        Directory.Exists(FixtureOutputDir()) && File.Exists(Path.Combine(FixtureOutputDir(), FixtureDll));

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T> where T : class
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
