namespace Reeve.Tests.Shared;

internal static class PoolFixtureAssemblies
{
    public static string PathOf(string fixtureName) => PathOf(fixtureName, fixtureName);

    public static string PathOf(string fixtureName, string assemblyName) =>
        Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixtureName, "bin", BuildConfiguration, TestBuildOutput.FixtureTargetFramework, assemblyName + ".dll"));

#if DEBUG
    private const string BuildConfiguration = "Debug";
#else
    private const string BuildConfiguration = "Release";
#endif
}
