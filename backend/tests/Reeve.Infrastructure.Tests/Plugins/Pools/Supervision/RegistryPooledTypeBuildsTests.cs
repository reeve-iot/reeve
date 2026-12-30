using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class RegistryPooledTypeBuildsTests
{
    private const string Type = "fixture.plugin";

    private static readonly PluginBuildRef.Artifact Artifact =
        new(Type, new string('a', 64), Guid.NewGuid(), "2.0.0", "Fixture.dll", new string('b', 64));

    private readonly PluginRegistry registry = TestPluginRegistry.Of();
    private readonly RegistryPooledTypeBuilds builds;
    private readonly FixedPoolAssignments assignments = new();
    private readonly PoolHostObservers observers = new(() => [], "replica-a", TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
    private readonly IInstalledPluginBuilds installed = Substitute.For<IInstalledPluginBuilds>();
    private readonly IPooledTypeVerification verification = Substitute.For<IPooledTypeVerification>();
    private PluginBuildRef? partsBuild;

    public RegistryPooledTypeBuildsTests()
    {
        builds = new RegistryPooledTypeBuilds(
            registry,
            Substitute.For<IPluginBuilds>(),
            installed,
            assignments,
            () => observers,
            () => verification,
            _ => partsBuild);
    }

    [Fact]
    public void A_type_that_has_only_parts_is_read_from_the_build_of_its_parts_owner_by_the_pool_it_is_assigned_to()
    {
        assignments.Assign(Type, "garage");
        partsBuild = Artifact;

        builds.BuildsOf(Type, observers.For("garage").ReplicaId).Should().Equal(Artifact);
    }

    [Fact]
    public void A_type_that_has_only_parts_is_not_read_by_a_pool_it_is_not_assigned_to()
    {
        assignments.Assign(Type, "garage");
        partsBuild = Artifact;

        builds.BuildsOf(Type, observers.For("attic").ReplicaId).Should().BeEmpty();
    }

    [Fact]
    public void A_pool_a_type_is_not_assigned_to_reads_only_the_build_the_backend_verifies_there()
    {
        assignments.Assign(Type, "garage");
        partsBuild = new PluginBuildRef.InDirectory("/plugins/fixture.plugin.dll");
        var attic = observers.For("attic").ReplicaId;
        verification.CandidatesOf(Type, attic).Returns([Artifact]);

        builds.BuildsOf(Type, attic).Should().Equal(Artifact);
        builds.BuildsOf(Type, observers.For("cellar").ReplicaId).Should().BeEmpty();
        builds.BuildsOf(Type, observers.For("garage").ReplicaId).Should().Equal(partsBuild);
    }

    [Fact]
    public async Task The_installed_build_is_looked_up_for_the_pool_that_asks()
    {
        assignments.Assign(Type, "garage");
        installed.FindAsync(Type, "garage", Arg.Any<CancellationToken>()).Returns(Artifact);

        var ofOwner = await builds.InstalledAsync(Type, observers.For("garage").ReplicaId, CancellationToken.None);
        var ofOther = await builds.InstalledAsync(Type, observers.For("attic").ReplicaId, CancellationToken.None);
        var ofNoPool = await builds.InstalledAsync(Type, PoolReplicaId.New(), CancellationToken.None);

        ofOwner.Should().Be(Artifact);
        ofOther.Should().BeNull();
        ofNoPool.Should().BeNull();
        await installed.ReceivedWithAnyArgs(2).FindAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_replica_whose_memory_still_names_the_old_pool_offers_the_installed_build_to_the_pool_the_rows_name()
    {
        assignments.Assign(Type, "garage");
        installed.FindAsync(Type, "attic", Arg.Any<CancellationToken>()).Returns(Artifact);

        var offered = await builds.InstalledAsync(Type, observers.For("attic").ReplicaId, CancellationToken.None);

        offered.Should().Be(Artifact);
    }

    [Fact]
    public void A_replica_that_is_no_observer_of_a_pool_reads_nothing()
    {
        assignments.Assign(Type, "garage");
        partsBuild = Artifact;

        builds.BuildsOf(Type, PoolReplicaId.New()).Should().BeEmpty();
    }

    [Fact]
    public void An_installed_type_that_is_not_registered_and_not_refused_is_behind()
    {
        builds.LoadOf(Type, "2.0.0").Should().BeOfType<PooledTypeLoad.Behind>();
    }

    [Fact]
    public void A_type_the_registry_refuses_is_refused_with_its_problem()
    {
        registry.Refuse(new NativePluginRefusal(Type, "2.0.0", NativePluginRefusals.NotStored, "The manifest is missing."));

        builds.LoadOf(Type, "2.0.0").Should().Be(new PooledTypeLoad.Refused("The manifest is missing."));
    }

    [Fact]
    public void A_type_without_an_installation_is_refused_as_not_installed()
    {
        builds.LoadOf(Type, null).Should().BeOfType<PooledTypeLoad.Refused>().Which.Text.Should().Contain("not installed");
    }
}
