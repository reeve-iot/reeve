using System.Text.Json;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginFloorBound
{
    private static readonly SdkCompatibilityVerdict Admitted = new(SdkCompatibilityOutcome.Compatible, null, null);

    public static SdkCompatibilityVerdict Judge(SemVer? floor, string entryAssemblyPath)
    {
        if (floor is not { } declared)
            return Admitted;
        var depsPath = Path.ChangeExtension(entryAssemblyPath, ".deps.json");
        if (!File.Exists(depsPath))
            return Admitted;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(depsPath));
            return SdkCompatibility.BuiltAgainst(document.RootElement) is { } builtAgainst
                ? SdkCompatibility.JudgeFloorBound(declared, builtAgainst)
                : Admitted;
        }
        catch (JsonException)
        {
            return new SdkCompatibilityVerdict(
                SdkCompatibilityOutcome.FloorBelowBuild,
                SdkCompatibility.FloorBelowBuildCode,
                $"The build's {Path.GetFileName(depsPath)} is not valid JSON, so the SDK it was compiled against cannot be read. Pack the plugin again.");
        }
    }
}
