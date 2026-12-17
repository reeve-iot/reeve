using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools;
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

    public RegistryPooledTypeBuildsTests()
    {
        builds = new RegistryPooledTypeBuilds(
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([])),
            Substitute.For<IPluginAssemblyHashes>(),
            Substitute.For<IPluginFileLists>(),
            () => records,
            Substitute.For<IPoolAssignments>(),
            () => throw new InvalidOperationException());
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
