using AwesomeAssertions;
using Reeve.Tests.Shared;

namespace Reeve.PluginDev.TestSupport;

internal static class FixtureBuilds
{
    public static string Directory(string fixture)
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "..", "backend", "tests", "Fixtures", fixture, "bin", BuildConfig, TestBuildOutput.FixtureTargetFramework));
        System.IO.Directory.Exists(path).Should().BeTrue($"the {fixture} fixture must be built before this test runs");
        return path;
    }

    private const string BuildConfig =
#if DEBUG
        "Debug";
#else
        "Release";
#endif
}
