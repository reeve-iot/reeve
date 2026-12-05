using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginDev.TestSupport;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Plugins.Declarations;

namespace Reeve.PluginDev.Tests;

public sealed class DeclaredSectionPinTests
{
    public static TheoryData<string> Types => new() { "observer-fixture", "blocks-only", "config-schema-fixture" };

    private static readonly Dictionary<string, (string Fixture, string Dll)> Builds = new()
    {
        ["observer-fixture"] = ("PluginWithObserver", "PluginWithObserver.dll"),
        ["blocks-only"] = ("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll"),
        ["config-schema-fixture"] = ("PluginWithConfigSchema", "Reeve.Plugins.ConfigSchemaFixture.dll"),
    };

    [Theory]
    [MemberData(nameof(Types))]
    public void The_section_committed_for_schema_version_1_reads_with_the_strict_reader(string pluginTypeId)
    {
        var reading = PluginDeclarations.Read(Committed(pluginTypeId));

        reading.Problem.Should().BeNull();
        reading.Declaration.Should().NotBeNull();
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void This_build_describes_the_fixture_as_the_committed_section_says(string pluginTypeId)
    {
        var reading = PluginDeclarations.Read(Committed(pluginTypeId));
        reading.Problem.Should().BeNull();
        var (fixture, dll) = Builds[pluginTypeId];

        var described = new PluginTypeDescriber().Describe(
            new DescribeTypeRequest(Path.Combine(FixtureBuilds.Directory(fixture), dll), pluginTypeId));

        PluginDeclarations.FirstDifference(reading.Declaration!, PluginDeclarations.Of(described)).Should().BeNull();
    }

    private static JsonElement Committed(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "declared", name + ".json");
        File.Exists(path).Should().BeTrue($"the committed section {name} must be copied beside the tests");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
    }
}
