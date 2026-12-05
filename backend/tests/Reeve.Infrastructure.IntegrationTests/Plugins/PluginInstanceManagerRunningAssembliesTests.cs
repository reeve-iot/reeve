using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Plugins.Validation;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstanceManagerRunningAssembliesTests : IDisposable
{
    private const string TypeId = "lazy-dependency";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "PIM_running_" + Guid.NewGuid().ToString("N"));
    private readonly string _databaseName = "pim_running_" + Guid.NewGuid().ToString("N");
    private readonly ReeveDbContext _db;
    private readonly Guid _instanceId = Guid.NewGuid();
    private PluginRuntimeRecords _records = null!;
    private IPluginAssemblyPaths _assemblyPaths = null!;

    public PluginInstanceManagerRunningAssembliesTests()
    {
        Directory.CreateDirectory(_root);
        _db = TestDbContextFactory.Create(_databaseName);
        _db.PluginInstances.Add(new PluginInstance(_instanceId, TypeId, "Running", true, DateTimeOffset.UtcNow));
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_root, true); } catch { }
    }

#if DEBUG
    private const string Config = "Debug";
#else
    private const string Config = "Release";
#endif

    private static string FixtureOut(string fixture) => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixture, "bin", Config, TestBuildOutput.FixtureTargetFramework));

    private const string WithFactory = "PluginWithLazyDependency/PluginWithLazyDependency";
    private const string WithoutFactory = "PluginWithTrigger/PluginWithTrigger";

    private static string FixtureDll(string fixture)
        => Path.Combine(FixtureOut(fixture.Split('/')[0]), fixture.Split('/')[1] + ".dll");

    private static bool FixturesBuilt() => File.Exists(FixtureDll(WithFactory)) && File.Exists(FixtureDll(WithoutFactory));

    private string Install(string version, string fixture = WithFactory)
    {
        var installDir = Path.Combine(_root, "repo", version);
        var entryDll = Path.GetFileName(FixtureDll(fixture));
        Directory.CreateDirectory(installDir);
        foreach (var dll in Directory.GetFiles(FixtureOut(fixture.Split('/')[0]), "*.dll"))
            File.Copy(dll, Path.Combine(installDir, Path.GetFileName(dll)), overwrite: true);
        File.WriteAllText(Path.Combine(installDir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{TypeId}}",
              "version": "{{version}}",
              "displayName": "Fixture",
              "dllAssetName": "{{entryDll}}",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        return Path.Combine(installDir, entryDll);
    }

    private void Pin(string version, int minutesFromNow = 0)
    {
        _db.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), TypeId, version, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(minutesFromNow)));
        _db.SaveChanges();
    }

    private PluginInstanceManager NewManager(IPluginFactory? registryFactory = null)
    {
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o
            .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(_databaseName))
            .UseTimescaleDb());
        services.AddScoped(_ => Substitute.For<Reeve.Application.Auditing.IAuditWriter>());
        services.AddSingleton(Reeve.Tests.Shared.IngestViewCaching.Standalone(new TestClock(DateTimeOffset.UtcNow)));
        services.AddScoped(sp => Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            sp.GetRequiredService<ReeveDbContext>(), TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance));

        var factories = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase);
        if (registryFactory is not null)
            factories[TypeId] = registryFactory;

        var registry = new PluginRegistry(factories, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-A");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        _records = new PluginRuntimeRecords(
            registry, new NativeBootLedger(), new SafeModeState(false, null), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
        var serviceScopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        _assemblyPaths = new InstalledAssemblyPaths(
            Options.Create(new PluginsOptions { PluginsDirectory = _root }), serviceScopeFactory,
            Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance);

        return new PluginInstanceManager(
            registry,
            Options.Create(new PluginsOptions { PluginsDirectory = _root }),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            serviceScopeFactory,
            NullLoggerFactory.Instance,
            Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            Substitute.For<ISystemClock>(),
            NullLogger<PluginInstanceManager>.Instance,
            TestDomainMetrics.Create(),
            Substitute.For<IPluginPreflightValidator>(),
            new NoOpCompatibilityEnforcer(),
            runtimeRecords: _records,
            instanceRows: new TablePluginInstanceRowStore(serviceScopeFactory),
            timeProvider: TimeProvider.System, eligibility: new Reeve.Infrastructure.Cluster.ReplicaEligibility(), generationGuard: PermissivePluginGenerationGuard.Instance,
            assemblyPaths: _assemblyPaths,
            pooledTypes: Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>());

    }

    private (string Path, string? Version) Running(PluginInstanceManager manager)
    {
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Running);
        return (manager.GetLoadedAssemblyPaths().SingleOrDefault() ?? string.Empty, _records.Get(_instanceId)!.Version);
    }

    [Fact]
    public async Task An_instance_started_from_its_pinned_install_reports_that_pin()
    {
        Assert.SkipUnless(FixturesBuilt(), "fixture DLLs not built in this configuration");
        Install("2.8.0");
        var pinned = Install("2.7.4");
        Pin("2.7.4");
        var manager = NewManager();

        await manager.StartInstanceAsync(_instanceId, default);

        Running(manager).Should().Be((pinned, "2.7.4"));
    }

    [Fact]
    public async Task The_service_and_an_instance_start_resolve_the_same_assembly()
    {
        Assert.SkipUnless(FixturesBuilt(), "fixture DLLs not built in this configuration");
        Install("2.8.0");
        var pinned = Install("2.7.4");
        Pin("2.7.4");
        var manager = NewManager();

        await manager.StartInstanceAsync(_instanceId, default);

        var resolved = _assemblyPaths.Resolve(TypeId).Should().BeOfType<PluginAssemblyPathSelection.Resolved>().Which;
        Running(manager).Path.Should().Be(resolved.Path);
        resolved.Path.Should().Be(pinned);
    }

    [Fact]
    public async Task An_instance_started_without_a_pin_reports_no_version()
    {
        Assert.SkipUnless(FixturesBuilt(), "fixture DLLs not built in this configuration");
        var newest = Install("2.8.0");
        var manager = NewManager();

        await manager.StartInstanceAsync(_instanceId, default);

        Running(manager).Should().Be((newest, (string?)null),
                "the newest directory is a guess, not the version the database asked for");
    }

    [Fact]
    public async Task An_instance_whose_install_exports_no_factory_runs_the_registrys_and_reports_no_version()
    {
        Assert.SkipUnless(FixturesBuilt(), "fixture DLLs not built in this configuration");
        var install = Install("2.7.4", fixture: WithoutFactory);
        Pin("2.7.4");
        var manager = NewManager(registryFactory: new RegistryFactory());

        await manager.StartInstanceAsync(_instanceId, default);

        Running(manager).Should().Be((install, (string?)null),
                "the registry's factory is whatever version it was registered at, not the install the path names");
    }

    [Fact]
    public async Task A_reload_to_a_new_pin_reports_the_new_version()
    {
        Assert.SkipUnless(FixturesBuilt(), "fixture DLLs not built in this configuration");
        Install("1.0.0");
        var next = Install("2.0.0");
        Pin("1.0.0");
        var manager = NewManager();
        await manager.StartInstanceAsync(_instanceId, default);
        Pin("2.0.0", minutesFromNow: 5);

        await manager.ReloadPluginInstanceAsync(_instanceId, default);

        Running(manager).Should().Be((next, "2.0.0"));
    }

    [Fact]
    public async Task A_reload_whose_pin_is_not_on_disk_keeps_reporting_the_version_still_running()
    {
        Assert.SkipUnless(FixturesBuilt(), "fixture DLLs not built in this configuration");
        var current = Install("1.0.0");
        Pin("1.0.0");
        var manager = NewManager();
        await manager.StartInstanceAsync(_instanceId, default);
        Pin("3.0.0", minutesFromNow: 5);

        await manager.ReloadPluginInstanceAsync(_instanceId, default);

        Running(manager).Should().Be((current, "1.0.0"),
                "the reload fell back to the loaded path, so the replica still runs 1.0.0 and must say so");
    }

    [Fact]
    public async Task A_reload_whose_new_install_yields_no_factory_reports_no_version()
    {
        Assert.SkipUnless(FixturesBuilt(), "fixture DLLs not built in this configuration");
        Install("1.0.0");
        var next = Install("2.0.0", fixture: WithoutFactory);
        Pin("1.0.0");
        var manager = NewManager(registryFactory: new RegistryFactory());
        await manager.StartInstanceAsync(_instanceId, default);
        Pin("2.0.0", minutesFromNow: 5);

        await manager.ReloadPluginInstanceAsync(_instanceId, default);

        Running(manager).Should().Be((next, (string?)null),
                "the registry's factory now runs, so neither 2.0.0 nor the 1.0.0 it replaced may be claimed");
    }

    [Fact]
    public async Task An_instance_with_no_install_on_disk_runs_the_registrys_factory_with_no_path_and_no_version()
    {
        Pin("1.0.0");
        var manager = NewManager(registryFactory: new RegistryFactory());

        await manager.StartInstanceAsync(_instanceId, default);

        Running(manager).Should().Be((string.Empty, (string?)null));
    }

    [Fact]
    public async Task A_stopped_instance_is_no_longer_reported()
    {
        Assert.SkipUnless(FixturesBuilt(), "fixture DLLs not built in this configuration");
        Install("1.0.0");
        Pin("1.0.0");
        var manager = NewManager();
        await manager.StartInstanceAsync(_instanceId, default);

        await manager.StopInstanceAsync(_instanceId, default);

        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        manager.GetLoadedAssemblyPaths().Should().BeEmpty();
    }

    private sealed class RegistryFactory : IPluginFactory
    {
        public string PluginTypeId => TypeId;
        public string DisplayName => "Registry";
        public string Description => "Stands in for a factory registered at some other version.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
            => Substitute.For<IReevePlugin>();
    }
}
