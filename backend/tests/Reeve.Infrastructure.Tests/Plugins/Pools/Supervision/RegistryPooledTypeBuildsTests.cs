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

    private readonly PluginRuntimeRecords records = TestPluginRuntimeRecords.Create();
    private readonly RegistryPooledTypeBuilds builds;
    private readonly FixedPoolAssignments assignments = new();
    private readonly PoolHostObservers observers = new(() => [], "replica-a", TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
    private readonly IInstalledPluginBuilds installed = Substitute.For<IInstalledPluginBuilds>();
    private readonly IPooledTypeVerification verification = Substitute.For<IPooledTypeVerification>();
    private string? partsPath;

    public RegistryPooledTypeBuildsTests()
    {
        builds = new RegistryPooledTypeBuilds(
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([])),
            Substitute.For<IPluginBuilds>(),
            installed,
            () => records,
            assignments,
            () => observers,
            () => verification,
            _ => partsPath);
    }

    [Fact]
    public void A_type_that_has_only_parts_is_read_from_the_path_of_its_parts_owner_by_the_pool_it_is_assigned_to()
    {
        assignments.Assign(Type, "garage");
        partsPath = "/plugins/fixture.plugin.dll";

        builds.BuildsOf(Type, observers.For("garage").ReplicaId).Should().Equal(new PluginBuildRef.InDirectory(partsPath));
    }

    [Fact]
    public void A_type_that_has_only_parts_is_not_read_by_a_pool_it_is_not_assigned_to()
    {
        assignments.Assign(Type, "garage");
        partsPath = "/plugins/fixture.plugin.dll";

        builds.BuildsOf(Type, observers.For("attic").ReplicaId).Should().BeEmpty();
    }

    [Fact]
    public void A_pool_a_type_is_not_assigned_to_reads_only_the_build_the_backend_verifies_there()
    {
        assignments.Assign(Type, "garage");
        partsPath = "/plugins/fixture.plugin.dll";
        var attic = observers.For("attic").ReplicaId;
        verification.CandidatesOf(Type, attic).Returns([Artifact]);

        builds.BuildsOf(Type, attic).Should().Equal(Artifact);
        builds.BuildsOf(Type, observers.For("cellar").ReplicaId).Should().BeEmpty();
        builds.BuildsOf(Type, observers.For("garage").ReplicaId).Should().Equal(new PluginBuildRef.InDirectory(partsPath));
    }

    [Fact]
    public async Task The_installed_build_is_looked_up_only_for_the_pool_the_type_is_assigned_to()
    {
        assignments.Assign(Type, "garage");
        installed.FindAsync(Type, Arg.Any<CancellationToken>()).Returns(Artifact);

        var ofOwner = await builds.InstalledAsync(Type, observers.For("garage").ReplicaId, CancellationToken.None);
        var ofOther = await builds.InstalledAsync(Type, observers.For("attic").ReplicaId, CancellationToken.None);

        ofOwner.Should().Be(Artifact);
        ofOther.Should().BeNull();
        await installed.ReceivedWithAnyArgs(1).FindAsync(default!, default);
    }

    [Fact]
    public void A_replica_that_is_no_observer_of_a_pool_reads_nothing()
    {
        assignments.Assign(Type, "garage");
        partsPath = "/plugins/fixture.plugin.dll";

        builds.BuildsOf(Type, PoolReplicaId.New()).Should().BeEmpty();
    }

    [Fact]
    public void A_type_that_is_not_registered_and_has_no_occurrence_is_behind()
    {
        builds.LoadOf(Type, "2.0.0").Should().BeOfType<PooledTypeLoad.Behind>();
    }

    [Fact]
    public void A_coded_refusal_of_the_version_the_generation_names_is_a_refusal_with_its_problem()
    {
        Record("2.0.0", NativePluginRefusals.Occurrence(NativePluginRefusals.ManifestMissing, "The manifest is missing."));

        builds.LoadOf(Type, "2.0.0").Should().Be(new PooledTypeLoad.Refused("The manifest is missing."));
    }

    [Fact]
    public void A_refusal_of_an_older_version_does_not_count_against_the_version_that_is_installed_now()
    {
        Record("1.0.0", NativePluginRefusals.Occurrence(NativePluginRefusals.ManifestMissing, "The manifest is missing."));

        builds.LoadOf(Type, "2.0.0").Should().BeOfType<PooledTypeLoad.Behind>();
    }

    [Theory]
    [InlineData("kind changed")]
    [InlineData("InvalidOperationException: The install broke.")]
    public void A_note_or_a_raw_exception_of_the_current_version_is_not_a_refusal(string reason)
    {
        Record("2.0.0", reason);

        builds.LoadOf(Type, "2.0.0").Should().BeOfType<PooledTypeLoad.Behind>();
    }

    [Fact]
    public void A_refusal_counts_only_against_a_version_the_generation_names()
    {
        Record("2.0.0", NativePluginRefusals.Occurrence(NativePluginRefusals.ManifestMissing, "The manifest is missing."));

        builds.LoadOf(Type, null).Should().BeOfType<PooledTypeLoad.Behind>();
    }

    [Fact]
    public void The_latest_coded_refusal_of_the_current_version_is_the_one_named()
    {
        Record("2.0.0", NativePluginRefusals.Occurrence(NativePluginRefusals.ManifestMissing, "The manifest is missing."));
        Record("2.0.0", NativePluginRefusals.Occurrence(NativePluginRefusals.AssemblyMissing, "The assembly is missing."));

        builds.LoadOf(Type, "2.0.0").Should().Be(new PooledTypeLoad.Refused("The assembly is missing."));
    }

    private void Record(string version, string reason) =>
        records.RecordOccurrence(Type, new FaultSubject.Registration(Type), version, reason);
}
