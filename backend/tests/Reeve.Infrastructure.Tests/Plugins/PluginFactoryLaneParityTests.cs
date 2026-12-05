using System.Diagnostics.Metrics;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginFactoryLaneParityTests : IDisposable
{
    private const string BareFactoryTypeId = "bare-factory";
    private const string BareFactoryDll = "Reeve.Plugins.BareFactory.dll";

    private readonly List<string> _tempDirs = new();

    private static readonly IOptions<PluginsOptions> DefaultOptions = Options.Create(new PluginsOptions());
    private static readonly IOptions<PluginOAuthOptions> DefaultOAuthOptions = Options.Create(new PluginOAuthOptions());

    [Fact]
    public async Task Instance_start_resolution_failure_returns_an_empty_provisional_grant_request()
    {
        var manager = CreateMinimalManager();
        var manifestRequest = new PluginManifestPermissions([PluginPermissions.DevicesRead], [], [], []);
        var method = typeof(PluginInstanceManager).GetMethod("ResolveRequestedAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        method.Should().NotBeNull();

        var resolution = await (Task<(Guid RepositoryId, PluginManifestPermissions Requested, bool Provisional)>)
            method!.Invoke(manager, [manifestRequest, "marketplace-plugin", CancellationToken.None, true])!;

        resolution.RepositoryId.Should().Be(Reeve.Domain.Entities.PluginGrant.BundledRepositoryId);
        resolution.Requested.Codes.Should().BeEmpty("a resolver failure must not inherit manifest permissions");
        resolution.Provisional.Should().BeTrue("the running-instance grant sweep must retry resolution");
    }

    [Fact]
    public async Task Instance_start_wires_a_retry_resolver_that_refuses_a_still_provisional_result()
    {
        var snapshot = new PluginGrantSnapshot("marketplace-plugin", Guid.NewGuid(), PluginManifestPermissions.Empty,
            PluginEffectiveGrant.AtRequested(PluginManifestPermissions.Empty));
        var stillProvisional = PluginInstanceManager.WithProvisionalResolver(snapshot, true,
            _ => Task.FromResult((Reeve.Domain.Entities.PluginGrant.BundledRepositoryId,
                PluginManifestPermissions.Empty, true)));

        stillProvisional.IsProvisional.Should().BeTrue();
        var act = () => stillProvisional.ResolveProvisionalAsync!(CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("The requested permission identity is still unresolved.");
    }

    [Fact]
    public void Manager_considers_a_provisional_empty_snapshot_stale_after_resolution()
    {
        var provisional = new PluginGrantSnapshot("marketplace-plugin", Guid.NewGuid(), PluginManifestPermissions.Empty,
            PluginEffectiveGrant.AtRequested(PluginManifestPermissions.Empty),
            ResolveProvisionalAsync: _ => Task.FromResult((Guid.NewGuid(), PluginManifestPermissions.Empty)));

        PluginInstanceManager.GrantSnapshotMatches(provisional, PluginEffectiveGrant.AtRequested(PluginManifestPermissions.Empty))
            .Should().BeFalse("the identity is still provisional even though its effective codes are empty");
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public void All_three_lanes_agree_on_an_assembly_that_declares_factories_without_a_registration()
    {
        var (dir, dllPath) = StageBareFactoryAssembly();
        WriteManifest(dir, BareFactoryTypeId, BareFactoryDll);

        var (factories, _, _, _, _, _) = NewLoader(new RecordingLogger()).Load(dir);
        var bootLaneTypeIds = factories.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();

        var hotInstall = NewLoader(new RecordingLogger())
            .LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(dir)!);
        var hotInstallTypeIds = hotInstall.Factory is null ? [] : new List<string> { hotInstall.Factory.PluginTypeId };

        var hotStart = InvokeHotStartLane(dllPath, BareFactoryTypeId);
        var hotStartTypeIds = hotStart is null ? [] : new List<string> { hotStart.PluginTypeId };

        bootLaneTypeIds.Should().Equal(hotInstallTypeIds).And.Equal(hotStartTypeIds,
            "the three lanes read the same DLL and must not disagree about which plugin types it exports");
        bootLaneTypeIds.Should().BeEmpty(
            "a factory reaches the host only through an IPluginRegistration, and this assembly declares none");
    }

    [Fact]
    public void Refusing_such_an_assembly_names_the_factory_types_and_the_fix()
    {
        var (dir, _) = StageBareFactoryAssembly();
        WriteManifest(dir, BareFactoryTypeId, BareFactoryDll);
        var logger = new RecordingLogger();

        NewLoader(logger).Load(dir);

        logger.Warnings.Should().Contain(w =>
            w.Contains("BareFactory", StringComparison.Ordinal)
            && w.Contains("IPluginRegistration", StringComparison.Ordinal));
    }

    [Fact]
    public void The_install_probe_refuses_an_assembly_that_declares_factories_without_a_registration()
    {
        var (_, dllPath) = StageBareFactoryAssembly();

        var inspection = NewLoader(new RecordingLogger()).InspectNativeRegistration(dllPath);

        inspection.Inspected.Should().BeTrue();
        inspection.DeclaresFactoriesWithoutRegistration.Should().BeTrue();
        inspection.FactoryTypeNames.Should().Contain(n => n.Contains("BareFactory", StringComparison.Ordinal),
            "the error must tell the author which types to list in the registration");
    }

    [Fact]
    public void The_install_probe_accepts_an_assembly_that_declares_no_factories_at_all()
    {
        var dir = NewTempDir();
        var dll = Path.Combine(dir, "Reeve.Plugins.NoFactories.dll");
        File.Copy(typeof(IPluginFactory).Assembly.Location, dll);

        var inspection = NewLoader(new RecordingLogger()).InspectNativeRegistration(dll);

        inspection.Inspected.Should().BeTrue();
        inspection.DeclaresFactoriesWithoutRegistration.Should().BeFalse();
    }

    [Fact]
    public void An_assembly_with_a_registration_still_loads_normally()
    {
        var dir = StageFixtureAssembly("PluginWithDuplicateId", "Reeve.Plugins.DuplicateId.dll");
        WriteManifest(dir, "duplicate-id", "Reeve.Plugins.DuplicateId.dll");

        var (factories, _, _, _, _, _) = NewLoader(new RecordingLogger()).Load(dir);

        factories.Keys.Should().Contain("duplicate-id");
    }

    [Fact]
    public void An_assembly_whose_candidates_all_fail_validation_reports_that_it_contributes_no_type()
    {
        var dir = StageFixtureAssembly("PluginWithInvalidManifest", "Reeve.Plugins.InvalidManifest.dll");
        WriteManifest(dir, "invalid-manifest", "Reeve.Plugins.InvalidManifest.dll");
        var logger = new RecordingLogger();

        NewLoader(logger).Load(dir);

        logger.Warnings.Should().Contain(w =>
            w.Contains("no plugin type", StringComparison.OrdinalIgnoreCase)
            && w.Contains("Reeve.Plugins.InvalidManifest.dll", StringComparison.Ordinal));
    }

    [Fact]
    public void An_installed_assembly_that_yields_no_factory_names_the_missing_type_at_warning()
    {
        var dir = NewTempDir();
        var abstractionsDll = typeof(IPluginFactory).Assembly.Location;
        File.Copy(abstractionsDll, Path.Combine(dir, "Reeve.Plugins.Empty.dll"));
        WriteManifest(dir, "ghost-plugin", "Reeve.Plugins.Empty.dll");
        var logger = new RecordingLogger();

        NewLoader(logger).Load(dir);

        logger.Warnings.Should().Contain(w =>
            w.Contains("ghost-plugin", StringComparison.Ordinal)
            && w.Contains("no plugin type", StringComparison.OrdinalIgnoreCase));
    }

    private PluginLoader NewLoader(ILogger<PluginLoader> logger) =>
        new(logger, EmptyInstallRecords.Scopes(), DefaultOptions, DefaultOAuthOptions, TestTypeRegistry.Create(), hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(EmptyInstallRecords.Scopes()));

    private string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "reeve-lane-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private (string Directory, string DllPath) StageBareFactoryAssembly()
    {
        var dir = StageFixtureAssembly("PluginWithBareFactory", BareFactoryDll);
        return (dir, Path.Combine(dir, BareFactoryDll));
    }

    private string StageFixtureAssembly(string fixtureProject, string conventionName)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var fixturePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixtureProject, "bin", config, TestBuildOutput.FixtureTargetFramework));
        Directory.Exists(fixturePath).Should().BeTrue($"fixture '{fixtureProject}' must be built at {fixturePath}");

        var dir = NewTempDir();
        foreach (var dll in Directory.GetFiles(fixturePath, "*.dll"))
            File.Copy(dll, Path.Combine(dir, Path.GetFileName(dll)), overwrite: true);

        var src = Path.Combine(dir, fixtureProject + ".dll");
        File.Exists(src).Should().BeTrue($"fixture assembly {fixtureProject}.dll must be present");
        File.Move(src, Path.Combine(dir, conventionName), overwrite: true);
        return dir;
    }

    private static void WriteManifest(string directory, string pluginTypeId, string dllAssetName) =>
        File.WriteAllText(Path.Combine(directory, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "1.0.0",
              "displayName": "{{pluginTypeId}}",
              "loader": "native",
              "dllAssetName": "{{dllAssetName}}"
            }
            """);

    private static IPluginFactory? InvokeHotStartLane(string assemblyPath, string pluginTypeId)
    {
        var manager = CreateMinimalManager();
        var method = typeof(PluginInstanceManager).GetMethod(
            "LoadFactoryFromAssemblyInContext",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        method.Should().NotBeNull("the hot-start lane's factory loader must still exist under this name");

        var context = new PluginLoadContext(assemblyPath);
        return (IPluginFactory?)method!.Invoke(manager, [assemblyPath, context, pluginTypeId]);
    }

    private static PluginInstanceManager CreateMinimalManager()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Substitute.For<Reeve.Application.Auditing.IAuditWriter>());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        return new PluginInstanceManager(
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            DefaultOptions,
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            scopeFactory,
            NullLoggerFactory.Instance,
            Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            Substitute.For<Reeve.Application.Abstractions.ISystemClock>(),
            NullLogger<PluginInstanceManager>.Instance,
            new DomainMetrics(new NoOpMeterFactory()),
            Substitute.For<Reeve.Application.Plugins.Validation.IPluginPreflightValidator>(),
            new AllowAllCompatibilityEnforcer(),
            instanceRows: new TablePluginInstanceRowStore(scopeFactory),
            timeProvider: TimeProvider.System,
            eligibility: new Reeve.Infrastructure.Cluster.ReplicaEligibility(),
            generationGuard: PermissivePluginGenerationGuard.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            assemblyPaths: new InstalledAssemblyPaths(DefaultOptions, scopeFactory, Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>());
    }

    private sealed class AllowAllCompatibilityEnforcer : Reeve.Application.Versioning.ICompatibilityEnforcer
    {
        public Reeve.Application.Versioning.CompatibilityEnforcementMode Mode
            => Reeve.Application.Versioning.CompatibilityEnforcementMode.Warn;

        public Reeve.Application.Versioning.CompatibilityDecision Evaluate(
            Reeve.Application.Versioning.CompatibilityRange range, out string? reason)
        {
            reason = null;
            return Reeve.Application.Versioning.CompatibilityDecision.Allowed;
        }
    }

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = [];
        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            _meters.Add(meter);
            return meter;
        }
        public void Dispose() { foreach (var m in _meters) m.Dispose(); }
    }

    private sealed class RecordingLogger : ILogger<PluginLoader>
    {
        private readonly List<(LogLevel Level, string Text)> _entries = new();

        public IReadOnlyList<string> Warnings
        {
            get { lock (_entries) return _entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Text).ToList(); }
        }

        public IReadOnlyList<string> Errors
        {
            get { lock (_entries) return _entries.Where(e => e.Level >= LogLevel.Error).Select(e => e.Text).ToList(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_entries) _entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
