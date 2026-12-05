using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins.Validation;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstanceManagerPinnedVersionLookupTests
{
    private const string TypeId = "acme";

    private static PluginInstanceManager BuildManager(IServiceScopeFactory scopeFactory) => new(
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
        assemblyPaths: new InstalledAssemblyPaths(Options.Create(new PluginsOptions()), scopeFactory, Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance));

    [Fact]
    public async Task Returns_the_version_recorded_by_the_installation()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), TypeId, "2.7.4", Guid.NewGuid(), DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var manager = BuildManager(ScopeFactoryForTests.Handing(db));

        manager.ResolvePinnedInstalledVersion(TypeId).Should().Be("2.7.4",
            "the installation record is the authoritative source of the pinned version");
    }

    [Fact]
    public async Task Still_pins_the_version_after_the_last_instance_and_its_grant_are_gone()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), TypeId, "3.1.0", Guid.NewGuid(), DateTimeOffset.UtcNow));
        db.PluginGrants.Add(new PluginGrant(
            Guid.NewGuid(), TypeId, [], [], [], DateTimeOffset.UtcNow, installedVersion: "9.9.9"));
        await db.SaveChangesAsync();

        var manager = BuildManager(ScopeFactoryForTests.Handing(db));

        manager.ResolvePinnedInstalledVersion(TypeId).Should().Be("3.1.0",
            "the installation record alone is authoritative — a grant that disagrees must never take precedence");
    }

    [Fact]
    public async Task Returns_null_when_no_installation_row_exists_for_the_type()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "other", "9.9.9", Guid.NewGuid(), DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var manager = BuildManager(ScopeFactoryForTests.Handing(db));

        manager.ResolvePinnedInstalledVersion(TypeId)
            .Should().BeNull("no installation for this type ⇒ nothing is pinned ⇒ the resolver falls back to newest-dir");
    }

    [Fact]
    public async Task Tie_breaks_on_the_most_recently_updated_installation_across_multiple_repos()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var lowerId = new Guid("00000000-0000-0000-0000-000000000001");
        var higherId = new Guid("00000000-0000-0000-0000-0000000000aa");
        var older = DateTimeOffset.UtcNow.AddHours(-2);
        var newer = DateTimeOffset.UtcNow;
        db.PluginInstallations.AddRange(
            new PluginInstallation(lowerId, TypeId, "older-from-lower-id", Guid.NewGuid(), older),
            new PluginInstallation(higherId, TypeId, "newer-from-higher-id", Guid.NewGuid(), newer));
        await db.SaveChangesAsync();

        var manager = BuildManager(ScopeFactoryForTests.Handing(db));

        manager.ResolvePinnedInstalledVersion(TypeId)
            .Should().Be("newer-from-higher-id",
                "the most-recently-updated row wins — the operator's last install/rollback is the intended "
                + "version, even though its RepositoryId sorts higher; ordering by the timestamp is provider-safe");
    }

    [Fact]
    public async Task Tie_breaks_deterministically_on_repository_id_when_update_timestamps_are_equal()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var lowerId = new Guid("00000000-0000-0000-0000-000000000001");
        var higherId = new Guid("00000000-0000-0000-0000-0000000000aa");
        var sameInstant = DateTimeOffset.UtcNow;
        db.PluginInstallations.AddRange(
            new PluginInstallation(higherId, TypeId, "from-higher-id", Guid.NewGuid(), sameInstant),
            new PluginInstallation(lowerId, TypeId, "from-lower-id", Guid.NewGuid(), sameInstant));
        await db.SaveChangesAsync();

        var manager = BuildManager(ScopeFactoryForTests.Handing(db));

        manager.ResolvePinnedInstalledVersion(TypeId)
            .Should().Be("from-lower-id",
                "with equal timestamps the final fallback is the lowest RepositoryId (ordinal) — still deterministic");
    }
}
