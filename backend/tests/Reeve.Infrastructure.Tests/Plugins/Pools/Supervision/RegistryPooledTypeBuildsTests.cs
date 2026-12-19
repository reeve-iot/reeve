using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Files;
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

    private readonly PluginRuntimeRecords records = TestPluginRuntimeRecords.Create();
    private readonly RegistryPooledTypeBuilds builds;
    private readonly FixedPoolAssignments assignments = new();
    private readonly PoolHostObservers observers = new(() => [], "replica-a", TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
    private readonly IPoolReplicas replicas = Substitute.For<IPoolReplicas>();
    private readonly IPooledTypeVerification verification = Substitute.For<IPooledTypeVerification>();
    private string? partsPath;

    public RegistryPooledTypeBuildsTests()
    {
        builds = new RegistryPooledTypeBuilds(
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([])),
            Substitute.For<IPluginAssemblyHashes>(),
            Substitute.For<IPluginFileLists>(),
            () => records,
            assignments,
            () => observers,
            () => replicas,
            () => verification,
            _ => partsPath);
    }

    [Fact]
    public void A_type_that_has_only_parts_is_read_from_the_path_of_its_parts_owner_by_the_pool_it_is_assigned_to()
    {
        assignments.Assign(Type, "garage");
        partsPath = "/plugins/fixture.plugin.dll";

        builds.PathsOf(Type, observers.For("garage").ReplicaId).Should().Equal(partsPath);
    }

    [Fact]
    public void A_type_that_has_only_parts_is_not_read_by_a_pool_it_is_not_assigned_to()
    {
        assignments.Assign(Type, "garage");
        partsPath = "/plugins/fixture.plugin.dll";

        builds.PathsOf(Type, observers.For("attic").ReplicaId).Should().BeEmpty();
    }

    [Fact]
    public void A_pool_it_is_not_assigned_to_reads_a_type_while_the_backend_verifies_the_type_in_that_pool()
    {
        assignments.Assign(Type, "garage");
        partsPath = "/plugins/fixture.plugin.dll";
        var attic = observers.For("attic").ReplicaId;
        verification.IsVerifying(attic, Type).Returns(true);

        builds.PathsOf(Type, attic).Should().Equal(partsPath);
        builds.PathsOf(Type, observers.For("cellar").ReplicaId).Should().BeEmpty();
    }

    [Fact]
    public void A_type_is_read_by_the_session_replica_of_the_pool_it_is_assigned_to_and_by_no_other_replica()
    {
        assignments.Assign(Type, "garage");
        partsPath = "/plugins/fixture.plugin.dll";
        var inGarage = PoolReplicaId.New();
        var inAttic = PoolReplicaId.New();
        replicas.Find(inGarage).Returns(new PoolReplica("garage", inGarage, Environment.ProcessId, Substitute.For<Reeve.PluginHost.Protocol.Session.IPoolCaller>(), CancellationToken.None));
        replicas.Find(inAttic).Returns(new PoolReplica("attic", inAttic, Environment.ProcessId, Substitute.For<Reeve.PluginHost.Protocol.Session.IPoolCaller>(), CancellationToken.None));

        builds.PathsOf(Type, inGarage).Should().Equal(partsPath);
        builds.PathsOf(Type, inAttic).Should().BeEmpty();
        builds.PathsOf(Type, PoolReplicaId.New()).Should().BeEmpty();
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
