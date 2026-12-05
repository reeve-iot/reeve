using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Plugins.Validation;
using Reeve.Application.Telemetry;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.IntegrationTests;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginHostedServiceRealManagerCancellationTests
{
    [Fact]
    public async Task Real_instance_manager_start_cancelled_by_the_host_stopping_does_not_log_error_or_warning()
    {
        using var db = TestDbContextFactory.Create($"plugin-real-manager-cancel-{Guid.NewGuid():N}");
        var instanceId = Guid.NewGuid();
        const string pluginTypeId = "plugin.cancel-on-stop";
        db.PluginInstances.Add(new PluginInstance(instanceId, pluginTypeId, "Cancel on stop", true, DateTimeOffset.UtcNow));
        (await db.PluginInstances.FindAsync(SeedIds.SystemPluginInstanceId))!.SetEnabled(false, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();

        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            db, TestDbContextFactory.DataProtectionProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);
        var ingestViews = Reeve.Tests.Shared.IngestViewCaching.Standalone(new TestClock(DateTimeOffset.UtcNow));
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(_ =>
        {
            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(ReeveDbContext)).Returns(db);
            provider.GetService(typeof(IntegrationSettingsStore)).Returns(settingsStore);
            provider.GetService(typeof(DeviceIngestViewCache)).Returns(ingestViews);
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            return scope;
        });

        var plugin = new CancellingPlugin();
        var factory = new CancellingPluginFactory(pluginTypeId, plugin);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory> { [pluginTypeId] = factory }, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var logProvider = new RecordingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logProvider));
        using var metrics = TestDomainMetrics.Create();
        var systemUserResolver = Substitute.For<IPluginSystemUserResolver>();
        systemUserResolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(Guid.NewGuid()));
        var hostServicesFactory = Substitute.For<IPluginHostServicesFactory>();
        hostServicesFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Substitute.For<IPluginHostServices>()));
        var manager = new PluginInstanceManager(
            registry,
            Options.Create(new PluginsOptions()),
            new InfrastructureDeviceStateFeed(loggerFactory.CreateLogger<InfrastructureDeviceStateFeed>()),
            new InfrastructureTypedDeviceStateFeed(loggerFactory.CreateLogger<InfrastructureTypedDeviceStateFeed>()),
            new InfrastructureDeviceEventFeed(loggerFactory.CreateLogger<InfrastructureDeviceEventFeed>()),
            Substitute.For<IPluginDeviceOwnershipIndex>(),
            scopeFactory,
            loggerFactory,
            hostServicesFactory,
            systemUserResolver,
            Substitute.For<Reeve.Application.Abstractions.ISystemClock>(),
            loggerFactory.CreateLogger<PluginInstanceManager>(),
            metrics,
            Substitute.For<IPluginPreflightValidator>(),
            new NoOpCompatibilityEnforcer(),
            instanceRows: new TablePluginInstanceRowStore(scopeFactory),
            TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), generationGuard: PermissivePluginGenerationGuard.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(registry),
            assemblyPaths: new InstalledAssemblyPaths(Options.Create(new PluginsOptions()), scopeFactory, Reeve.Application.Versioning.HostRuntimeVersion.Current, Microsoft.Extensions.Logging.Abstractions.NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance));


        var pluginOptions = Options.Create(new PluginsOptions());
        var triggerRegistry = new TriggerPluginRegistry([], []);
        var wasmActivator = new WasmBootRegistrationActivator(
            Substitute.For<IWasmRegistrar>(), registry,
            pluginOptions, loggerFactory.CreateLogger<WasmBootRegistrationActivator>(), scopeFactory, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
        var service = new PluginHostedService(
            manager,
            registry,
            wasmActivator,
            new PluginArtifactBootReconciler(scopeFactory, Substitute.For<IPluginArtifactRePull>(),
                loggerFactory.CreateLogger<PluginArtifactBootReconciler>()),
            new PluginOrphanArtifactBootReporter(new EfPluginInstallationRecords(scopeFactory), pluginOptions,
                loggerFactory.CreateLogger<PluginOrphanArtifactBootReporter>()),
            scopeFactory,
            new TablePluginInstanceRowStore(scopeFactory),
            new Reeve.Application.Bootstrap.SafeModeState(false, null),
            new PluginStartupState(),
            new ServingReplicaPhase(),
            TimeProvider.System,
            loggerFactory.CreateLogger<PluginHostedService>());

        await service.StartAsync(CancellationToken.None);
        await plugin.Started.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None);

        logProvider.Entries.Where(entry => entry.Level is LogLevel.Error or LogLevel.Warning).Should().BeEmpty();
    }

    private sealed class CancellingPluginFactory(string pluginTypeId, IReevePlugin plugin) : IPluginFactory
    {
        public string PluginTypeId => pluginTypeId;
        public string DisplayName => "Cancel on stop";
        public string Description => "Cancels startup with the host token.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => Array.Empty<PluginConfigField>();
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) => plugin;
    }

    private sealed class CancellingPlugin : IReevePlugin
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _started.TrySetResult();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Unknown, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public List<LogEntry> Entries { get; } = [];
        public ILogger CreateLogger(string categoryName) => new RecordingLogger(categoryName, Entries);
        public void Dispose() { }

        private sealed class RecordingLogger(string category, List<LogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Add(new LogEntry(logLevel, category, formatter(state, exception), exception?.GetType().Name));
        }
    }

    private sealed record LogEntry(LogLevel Level, string Category, string Message, string? ExceptionType);
}
