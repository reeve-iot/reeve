namespace Reeve.PluginHost.Tests.Loading;

internal static class PoolFixtureAssemblies
{
    public static string PathOf(string fixtureName) =>
        Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixtureName, "bin", BuildConfiguration, Reeve.Tests.Shared.TestBuildOutput.FixtureTargetFramework, fixtureName + ".dll"));

#if DEBUG
    private const string BuildConfiguration = "Debug";
#else
    private const string BuildConfiguration = "Release";
#endif
}
