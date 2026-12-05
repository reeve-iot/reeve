using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Plugins.Validation;
using Reeve.Application.Telemetry;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;

namespace Reeve.Tests.Shared;

public abstract class PluginInstanceManagerExitTestCore : IDisposable
{
    protected const string TypeId = "lazy-dependency";
    protected const string Registered = "3.0.0";

    protected readonly string _root = Path.Combine(Path.GetTempPath(), "PIM_outcome_" + Guid.NewGuid().ToString("N"));
    protected readonly Guid _instanceId = Guid.NewGuid();
    protected readonly StubLifetime _lifetime = new();
    protected readonly IPluginHostServicesFactory _hostServices = Substitute.For<IPluginHostServicesFactory>();
    protected ICompatibilityEnforcer _enforcer = new FixedEnforcer(CompatibilityDecision.Allowed);
    protected int? _failingDbScope;
    protected PluginRuntimeRecords _records = null!;
    protected readonly IPluginPreflightValidator _preflight = Substitute.For<IPluginPreflightValidator>();
    protected readonly Reeve.Application.Auditing.IAuditWriter _audit = Substitute.For<Reeve.Application.Auditing.IAuditWriter>();
    protected IPluginReloadGuard? _reloadGuard;
    protected readonly Reeve.Infrastructure.Cluster.ReplicaEligibility _eligibility = new();
    protected TimeProvider ManagerTimeProvider { get; set; } = TimeProvider.System;
    protected IHostRuntimeVersion ManagerRuntimeVersion { get; set; } = HostRuntimeVersion.Current;

    protected PluginRegistry Registry { get; private set; } = null!;

    protected PluginInstanceManagerExitTestCore() => Directory.CreateDirectory(_root);

    public virtual void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

#if DEBUG
    protected const string Config = "Debug";
#else
    protected const string Config = "Release";
#endif

    protected const string WithFactory = "PluginWithLazyDependency/PluginWithLazyDependency";
    protected const string WithoutFactory = "PluginWithTrigger/PluginWithTrigger";

    protected static string FixtureOut(string fixture) => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixture, "bin", Config, TestBuildOutput.FixtureTargetFramework));

    protected static string FixtureDll(string fixture)
        => Path.Combine(FixtureOut(fixture.Split('/')[0]), fixture.Split('/')[1] + ".dll");

    protected static bool FixturesBuilt() => File.Exists(FixtureDll(WithFactory)) && File.Exists(FixtureDll(WithoutFactory));

    protected abstract IServiceScopeFactory ScopeFactory(IServiceCollection services);

    protected abstract DomainMetrics CreateMetrics();

    protected virtual IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) =>
        new TablePluginInstanceRowStore(scopeFactory);


    protected void Install(string version, string fixture, string? pluginTypeId = null, string? describedAs = null, bool keepSensitiveFields = false)
    {
        var installDir = Path.Combine(_root, "repo", version);
        Directory.CreateDirectory(installDir);
        foreach (var dll in Directory.GetFiles(FixtureOut(fixture.Split('/')[0]), "*.dll"))
            File.Copy(dll, Path.Combine(installDir, Path.GetFileName(dll)), overwrite: true);
        DeclaredManifests.Write(
            installDir, Path.Combine(installDir, Path.GetFileName(FixtureDll(fixture))), pluginTypeId ?? TypeId, version,
            adjust: descriptor => ForTheRig(descriptor, keepSensitiveFields), describedAs: describedAs);
    }

    private static Reeve.PluginHost.Protocol.Plugins.PluginTypeDescriptor ForTheRig(
        Reeve.PluginHost.Protocol.Plugins.PluginTypeDescriptor descriptor, bool keepSensitiveFields)
    {
        if (descriptor.Factory is not { } factory)
            return descriptor;

        var hosts = factory.RequestedHosts.Count > 0 && !factory.RequestedPermissions.Contains("http.outbound")
            ? []
            : factory.RequestedHosts;
        return descriptor with
        {
            Factory = factory with
            {
                RequestedHosts = hosts,
                ConfigurationSchema = keepSensitiveFields
                    ? factory.ConfigurationSchema
                    : factory.ConfigurationSchema.Select(field => field with { Sensitive = false }).ToList(),
            },
        };
    }

    private protected InfrastructureDeviceStateFeed StateFeed { get; private set; } = null!;
    private protected InfrastructureTypedDeviceStateFeed TypedStateFeed { get; private set; } = null!;
    private protected PluginDeviceOwnershipIndex OwnershipIndex { get; private set; } = null!;

    protected PluginInstanceManager NewManager(
        IPluginFactory? registryFactory = null, string? registeredAt = Registered, IReadOnlySet<string>? instanceless = null,
        ILogger<PluginInstanceManager>? logger = null, DomainMetrics? metrics = null,
        Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes? pooledTypes = null, string? registryTypeId = null)
    {
        var services = new ServiceCollection();
        var ingestCacheClock = Substitute.For<ISystemClock>();
        services.AddSingleton(IngestViewCaching.Standalone(ingestCacheClock));
        var scopeFactory = ScopeFactory(services);
        var factories = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase);
        var versions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (registryFactory is not null)
        {
            factories[registryTypeId ?? TypeId] = registryFactory;
            versions[registryTypeId ?? TypeId] = registeredAt;
        }

        var registry = new PluginRegistry(factories, new DiscoveryMatcherIndex([]), ManagerTimeProvider,
            new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>(), instancelessPluginTypeIds: instanceless,
            versions: versions);
        Registry = registry;
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-A");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
        var clock = Substitute.For<ISystemClock>();
        _records = new PluginRuntimeRecords(
            registry, new NativeBootLedger(), new SafeModeState(false, null), identity, membership, clock, _lifetime);

        StateFeed = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        TypedStateFeed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        OwnershipIndex = new PluginDeviceOwnershipIndex();
        var failingScopes = new FailingScopeFactory(scopeFactory, _failingDbScope);
        return new PluginInstanceManager(
            registry,
            Options.Create(new PluginsOptions { PluginsDirectory = _root }),
            StateFeed,
            TypedStateFeed,
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            OwnershipIndex,
            failingScopes,
            NullLoggerFactory.Instance,
            _hostServices,
            Substitute.For<IPluginSystemUserResolver>(),
            clock,
            logger ?? NullLogger<PluginInstanceManager>.Instance,
            metrics ?? CreateMetrics(),
            _preflight,
            _enforcer,
            reloadGuard: _reloadGuard,
            runtimeRecords: _records,
            lifetime: _lifetime,
            instanceRows: CreateInstanceRowStore(scopeFactory),
            timeProvider: ManagerTimeProvider, assemblyPaths: new InstalledAssemblyPaths(Options.Create(new PluginsOptions { PluginsDirectory = _root }), failingScopes, ManagerRuntimeVersion, NullLogger<InstalledAssemblyPaths>.Instance), eligibility: _eligibility,
            generationGuard: CreateGenerationGuard(),
            pooledTypes: pooledTypes ?? new RefusingPooledTypes());
    }

    protected virtual Reeve.Infrastructure.Plugins.Cluster.IPluginGenerationGuard CreateGenerationGuard() => PermissivePluginGenerationGuard.Instance;

    protected IReadOnlyList<FaultOccurrences> Occurrences(string typeId = TypeId) => _records.Occurrences.ForType(typeId);

    protected static PluginRepositoryRelease Release(string version) => new(
        Guid.NewGuid(), Guid.NewGuid(), version, DateTimeOffset.UnixEpoch, "{}", "oci://x", new string('0', 64),
        isYanked: false, DateTimeOffset.UnixEpoch);

    protected sealed class StubFactory : IPluginFactory
    {
        public string DeclaredTypeId { get; init; } = TypeId;
        public bool PermissionsThrow { get; init; }
        public bool CreateThrows { get; init; }
        public IReadOnlyList<string> Requested { get; init; } = [];
        public StubPlugin Plugin { get; init; } = new();

        public string PluginTypeId => DeclaredTypeId;
        public string DisplayName => "Stub";
        public string Description => "Stands in for a factory registered at some version.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReadOnlyList<string> RequestedPermissions =>
            PermissionsThrow ? throw new InvalidOperationException("permissions getter threw") : Requested;

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            CreateThrows ? throw new InvalidOperationException("create threw") : Plugin;
    }

    protected class StubPlugin : IReevePlugin
    {
        public Exception? StartThrows { get; init; }
        public Exception? StopThrows { get; init; }
        public Exception? DisposeThrows { get; set; }
        public Action<CancellationToken>? OnStart { get; init; }
        public Action<CancellationToken>? OnStop { get; init; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            OnStart?.Invoke(cancellationToken);
            return StartThrows is null ? Task.CompletedTask : throw StartThrows;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            OnStop?.Invoke(cancellationToken);
            return StopThrows is null ? Task.CompletedTask : throw StopThrows;
        }

        public PluginHealthReport GetHealth() => throw new NotSupportedException();

        public ValueTask DisposeAsync() => DisposeThrows is null ? ValueTask.CompletedTask : throw DisposeThrows;
    }

    protected sealed class DrainablePlugin : StubPlugin, Reeve.PluginAbstractions.Reload.IPluginDrainable
    {
        public Func<CancellationToken, Task<byte[]?>> Capture { get; init; } = _ => Task.FromResult<byte[]?>([1]);
        public Exception? RestoreThrows { get; init; }
        public Action<CancellationToken>? OnRestore { get; init; }

        public Task<byte[]?> CaptureStateAsync(CancellationToken ct) => Capture(ct);

        public Task RestoreStateAsync(byte[] state, CancellationToken ct)
        {
            OnRestore?.Invoke(ct);
            return RestoreThrows is null ? Task.CompletedTask : throw RestoreThrows;
        }
    }

    protected sealed class FixedEnforcer(
        CompatibilityDecision decision, string? reason = null, Action? onEvaluate = null) : ICompatibilityEnforcer
    {
        public CompatibilityDecision Decision { get; set; } = decision;

        public CompatibilityEnforcementMode Mode => CompatibilityEnforcementMode.Enforce;

        public CompatibilityDecision Evaluate(CompatibilityRange range, out string? why)
        {
            onEvaluate?.Invoke();
            why = reason;
            return Decision;
        }
    }

    protected sealed class FailingScopeFactory(IServiceScopeFactory inner, int? failing) : IServiceScopeFactory
    {
        private int _created;

        public IServiceScope CreateScope()
        {
            var scope = inner.CreateScope();
            if (failing is null || ++_created != failing)
                return scope;

            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(Arg.Any<Type>()).Returns(call => (Type)call[0] == typeof(Reeve.Infrastructure.Persistence.ReeveDbContext)
                ? throw new InvalidOperationException("database unreachable")
                : scope.ServiceProvider.GetService((Type)call[0]));
            var failingScope = Substitute.For<IServiceScope>();
            failingScope.ServiceProvider.Returns(provider);
            return failingScope;
        }
    }

    protected sealed class StubLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => Stop();

        public void Stop() => _stopping.Cancel();
    }
}

internal sealed class RefusingPooledTypes : Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes
{
    public Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection FactoryAt(string pluginTypeId, string assemblyPath) =>
        new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection.Refused(
            "test_no_pooled_types", $"The rig of this test holds no pooled types; '{pluginTypeId}' cannot start from '{Path.GetFileName(assemblyPath)}'.");
}

internal sealed class ScriptedPooledTypes(
    Func<string, string, Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection> factoryAt)
    : Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes
{
    public List<(string PluginTypeId, string AssemblyPath)> Asked { get; } = [];

    public Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection FactoryAt(string pluginTypeId, string assemblyPath)
    {
        Asked.Add((pluginTypeId, assemblyPath));
        return factoryAt(pluginTypeId, assemblyPath);
    }
}
