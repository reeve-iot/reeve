namespace Reeve.PluginPackaging.Versioning;

public enum PluginBuildRefusal
{
    NoBuilds,
    TargetFrameworkUnsupported,
    SdkFloorUnmet,
}

public abstract record PluginBuildSelection
{
    private PluginBuildSelection() { }

    public sealed record Selected(PluginBuildDeclaration Build, SemVer? UnmetFloor = null) : PluginBuildSelection;

    public sealed record Refused(PluginBuildRefusal Reason, int? RequiredRuntimeMajor, SemVer? RequiredSdkVersion) : PluginBuildSelection;
}

public static class PluginBuildSelector
{
    public static PluginBuildSelection Select(
        IReadOnlyList<PluginBuildDeclaration> builds, int runtimeMajor, SemVer? sdkVersion, bool warnOnFloor)
    {
        if (builds.Count == 0)
            return new PluginBuildSelection.Refused(PluginBuildRefusal.NoBuilds, null, null);

        var candidates = builds.Where(build => build.FrameworkMajor is not { } major || major <= runtimeMajor).ToList();
        if (candidates.Count == 0)
            return new PluginBuildSelection.Refused(
                PluginBuildRefusal.TargetFrameworkUnsupported, builds.Min(build => build.FrameworkMajor), null);

        var meeting = candidates.Where(build => MeetsFloor(build, sdkVersion)).ToList();
        if (meeting.Count > 0)
            return new PluginBuildSelection.Selected(Highest(meeting));

        var lowestFloor = candidates.Min(build => build.Compatibility.MinInclusive)!.Value;
        if (!warnOnFloor)
            return new PluginBuildSelection.Refused(PluginBuildRefusal.SdkFloorUnmet, null, lowestFloor);

        var highest = Highest(candidates);
        return new PluginBuildSelection.Selected(highest, highest.Compatibility.MinInclusive);
    }

    private static bool MeetsFloor(PluginBuildDeclaration build, SemVer? sdkVersion) =>
        sdkVersion is not { } sdk
        || build.TargetFramework is null
        || build.Compatibility.MinInclusive is not { } floor
        || floor <= sdk;

    private static PluginBuildDeclaration Highest(IReadOnlyList<PluginBuildDeclaration> builds) =>
        builds.OrderByDescending(build => build.FrameworkMajor ?? 0).First();
}
