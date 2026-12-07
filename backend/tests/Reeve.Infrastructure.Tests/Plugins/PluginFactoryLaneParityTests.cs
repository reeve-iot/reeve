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
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginFactoryLaneParityTests
{
    private static readonly IOptions<PluginsOptions> DefaultOptions = Options.Create(new PluginsOptions());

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

    private static PluginInstanceManager CreateMinimalManager()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Substitute.For<Reeve.Application.Auditing.IAuditWriter>());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        return new PluginInstanceManager(
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])),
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
            new AllowAllCompatibilityEnforcer(),
            instanceRows: new TablePluginInstanceRowStore(scopeFactory),
            timeProvider: TimeProvider.System,
            eligibility: new Reeve.Infrastructure.Cluster.ReplicaEligibility(),
            generationGuard: PermissivePluginGenerationGuard.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            assemblyPaths: new InstalledAssemblyPaths(DefaultOptions, scopeFactory, Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance));
    }

    private sealed class AllowAllCompatibilityEnforcer : Reeve.Application.Versioning.ICompatibilityEnforcer
    {
        public Reeve.Application.Versioning.CompatibilityEnforcementMode Mode
            => Reeve.Application.Versioning.CompatibilityEnforcementMode.Warn;

        public Reeve.Application.Versioning.CompatibilityDecision Evaluate(
            Reeve.PluginPackaging.CompatibilityRange range, out string? reason)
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
}
