using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginFloorBoundTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("floor-bound").FullName;

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private string Entry(string? builtAgainst)
    {
        var entry = Path.Combine(directory, "P.dll");
        File.WriteAllText(entry, "x");
        if (builtAgainst is not null)
            File.WriteAllText(
                Path.Combine(directory, "P.deps.json"),
                "{\"libraries\":{\"Reeve.PluginAbstractions/" + builtAgainst + "\":{\"type\":\"package\"}}}");
        return entry;
    }

    private static SemVer V(string text)
    {
        var version = SemVer.TryParse(text, out var parsedVersion) ? parsedVersion : default;
        return version;
    }

    [Theory]
    [InlineData("1.4.0", "1.4.0")]
    [InlineData("1.5.0", "1.4.0")]
    public void A_floor_at_or_above_the_version_the_build_was_compiled_against_is_admitted(string floor, string builtAgainst)
    {
        PluginFloorBound.Judge(V(floor), Entry(builtAgainst)).IsCompatible.Should().BeTrue();
    }

    [Theory]
    [InlineData("1.3.0", "1.4.0")]
    [InlineData("2.0.0", "1.4.0")]
    [InlineData("1.9.0", "2.0.0")]
    public void A_floor_below_the_compiled_version_or_in_another_major_is_refused_as_below_the_build(string floor, string builtAgainst)
    {
        var verdict = PluginFloorBound.Judge(V(floor), Entry(builtAgainst));

        verdict.IsCompatible.Should().BeFalse();
        verdict.ReasonCode.Should().Be("sdk_floor_below_build");
    }

    [Fact]
    public void A_build_whose_deps_file_names_no_plugin_abstractions_version_is_not_bounded()
    {
        PluginFloorBound.Judge(V("1.0.0"), Entry(builtAgainst: null)).IsCompatible.Should().BeTrue();
    }

    [Fact]
    public void A_build_with_no_floor_is_left_to_the_floor_gates()
    {
        PluginFloorBound.Judge(null, Entry("1.4.0")).IsCompatible.Should().BeTrue();
    }
}
