using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class ReservedPluginTypeIdBootLaneTests
{
    private const string ReservedId = "instances";

    [Fact]
    public async Task Starting_an_instance_of_a_reserved_plugin_type_id_is_refused()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(
            instanceId, ReservedId, "Dropped before the guard existed", true, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var logger = new RecordingLogger<PluginInstanceManager>();
        var manager = NewInstanceManager(db, logger);

        await manager.StartInstanceAsync(instanceId, default);

        manager.IsInstanceRunning(instanceId).Should().BeFalse();
        logger.Errors.Should().Contain(e =>
            e.Contains(ReservedId, StringComparison.Ordinal)
            && e.Contains("api/plugins", StringComparison.Ordinal));
    }

    private static PluginRegistry EmptyPluginRegistry() =>
        new(new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
            new DiscoveryMatcherIndex([]),
            timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    private static PluginInstanceManager NewInstanceManager(ReeveDbContext db, ILogger<PluginInstanceManager> logger) =>
        new(
            EmptyPluginRegistry(),
            Options.Create(new PluginsOptions()),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            ScopeFactoryForTests.Handing(db),
            NullLoggerFactory.Instance,
            Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            Substitute.For<Reeve.Application.Abstractions.ISystemClock>(),
            logger,
            TestDomainMetrics.Create(),
            Substitute.For<Reeve.Application.Plugins.Validation.IPluginPreflightValidator>(),
            new NoOpCompatibilityEnforcer(),
            new TablePluginInstanceRowStore(ScopeFactoryForTests.Handing(db)),
            TimeProvider.System,
            new Reeve.Infrastructure.Cluster.ReplicaEligibility(),
            Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            assemblyPaths: new InstalledAssemblyPaths(Options.Create(new PluginsOptions()), ScopeFactoryForTests.Handing(db), Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance));

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Text)> entries = [];

        public IReadOnlyList<string> Errors
        {
            get { lock (entries) return entries.Where(e => e.Level >= LogLevel.Error).Select(e => e.Text).ToList(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (entries) entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
