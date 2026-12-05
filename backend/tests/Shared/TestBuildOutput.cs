using System.Linq;
using System.Reflection;

namespace Reeve.Tests.Shared;

internal static class TestBuildOutput
{
#if DEBUG
    public const string Configuration = "Debug";
#else
    public const string Configuration = "Release";
#endif

    public static readonly string FixtureTargetFramework = Metadata("ReeveSdkTargetFramework");

    private static string Metadata(string key) =>
        typeof(TestBuildOutput).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(a => a.Key == key)?.Value is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException(
                $"The test assembly carries no {key} metadata; Directory.Build.targets stamps it on test projects.");
}
