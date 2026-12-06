namespace Reeve.Tests.Shared;

internal static class PoolFixtureAssemblies
{
    public static string PathOf(string fixtureName) => PathOf(fixtureName, fixtureName);

    public static string PathOf(string fixtureName, string assemblyName) =>
        Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixtureName, "bin", TestBuildOutput.Configuration, TestBuildOutput.FixtureTargetFramework, assemblyName + ".dll"));
}
