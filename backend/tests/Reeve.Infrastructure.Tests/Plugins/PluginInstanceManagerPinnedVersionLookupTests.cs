using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins.Validation;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstanceManagerPinnedVersionLookupTests
{
    private const string TypeId = "acme";

    private static PluginInstanceManager BuildManager(
        IServiceScopeFactory scopeFactory, ILogger<InstalledAssemblyPaths>? assemblyPathsLogger = null) => new(
        new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
        Options.Create(new PluginsOptions()),
        new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
        new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
        new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
        Substitute.For<IPluginDeviceOwnershipIndex>(),
        scopeFactory,
        NullLoggerFactory.Instance,
        Substitute.For<IPluginHostServicesFactory>(),
        Substitute.For<IPluginSystemUserResolver>(),
        Substitute.For<ISystemClock>(),
        NullLogger<PluginInstanceManager>.Instance,
        TestDomainMetrics.Create(),
        Substitute.For<IPluginPreflightValidator>(),
        Substitute.For<ICompatibilityEnforcer>(),
        Substitute.For<IPluginInstanceRowStore>(),
        TimeProvider.System,
        new Reeve.Infrastructure.Cluster.ReplicaEligibility(),
        Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
        assemblyPaths: new InstalledAssemblyPaths(Options.Create(new PluginsOptions()), scopeFactory, Reeve.Application.Versioning.HostRuntimeVersion.Current, (assemblyPathsLogger ?? NullLogger<InstalledAssemblyPaths>.Instance)), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance));

    [Fact]
    public void Fails_safe_to_null_and_logs_a_warning_when_the_db_scope_throws()
    {
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(_ => throw new InvalidOperationException("boom"));
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        var logger = Substitute.For<ILogger<InstalledAssemblyPaths>>();
        var manager = BuildManager(scopeFactory, logger);

        var result = manager.ResolvePinnedInstalledVersion(TypeId);

        result.Should().BeNull("a resolution hiccup must never block a start/reload — fail safe to null");
        logger.ReceivedCalls()
            .Any(c => c.GetMethodInfo().Name == nameof(ILogger.Log)
                && c.GetArguments()[0] is LogLevel.Warning)
            .Should().BeTrue("the fail-safe path logs a warning, mirroring ResolveRequestedAsync");
    }
}
