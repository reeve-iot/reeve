using Reeve.PluginPackaging;

namespace Reeve.Application.Versioning;

public abstract record PluginBuildSelection
{
    private PluginBuildSelection() { }

    public sealed record Selected(PluginBuildDeclaration Build, SemVer? UnmetFloor = null) : PluginBuildSelection;

    public sealed record Refused(PluginEntryRefusal Code, int? RequiredRuntimeMajor, SemVer? RequiredHostVersion) : PluginBuildSelection;
}

public static class PluginBuildSelector
{
    public static PluginBuildSelection Select(
        IReadOnlyList<PluginBuildDeclaration> builds, int runtimeMajor, SemVer? hostVersion, bool warnOnFloor)
    {
        if (builds.Count == 0)
            return new PluginBuildSelection.Refused(PluginEntryRefusal.InvalidManifest, null, null);

        var candidates = builds.Where(build => build.FrameworkMajor is not { } major || major <= runtimeMajor).ToList();
        if (candidates.Count == 0)
            return new PluginBuildSelection.Refused(
                PluginEntryRefusal.TargetFrameworkUnsupported, builds.Min(build => build.FrameworkMajor), null);

        var meeting = candidates.Where(build => MeetsFloor(build, hostVersion)).ToList();
        if (meeting.Count > 0)
            return new PluginBuildSelection.Selected(Highest(meeting));

        var lowestFloor = candidates.Min(build => build.Compatibility.MinInclusive)!.Value;
        if (!warnOnFloor)
            return new PluginBuildSelection.Refused(PluginEntryRefusal.MinBackendVersion, null, lowestFloor);

        var highest = Highest(candidates);
        return new PluginBuildSelection.Selected(highest, highest.Compatibility.MinInclusive);
    }

    private static bool MeetsFloor(PluginBuildDeclaration build, SemVer? hostVersion) =>
        hostVersion is not { } host
        || build.TargetFramework is null
        || build.Compatibility.MinInclusive is not { } floor
        || floor <= host;

    private static PluginBuildDeclaration Highest(IReadOnlyList<PluginBuildDeclaration> builds) =>
        builds.OrderByDescending(build => build.FrameworkMajor ?? 0).First();
}
