using System.Text.RegularExpressions;
using Reeve.Domain.Entities;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Plugins;

public static partial class AutoUpdateMatcher
{
    [GeneratedRegex(@"^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)(?:-(?<prerelease>[^+]*))?(?:\+.*)?$")]
    private static partial Regex SemVerRegex { get; }

    public static bool Permits(PluginAutoUpdateMode mode, string baselineVersion, string candidateVersion)
    {
        if (mode == PluginAutoUpdateMode.None) return false;
        if (!TryParse(baselineVersion, out var baseline)) return false;
        if (!TryParse(candidateVersion, out var candidate)) return false;

        if (Compare(candidate, baseline) <= 0) return false;
        if (baseline.Prerelease is null && candidate.Prerelease is not null) return false;

        return mode switch
        {
            PluginAutoUpdateMode.FollowLatestPatch =>
                candidate.Major == baseline.Major && candidate.Minor == baseline.Minor,
            PluginAutoUpdateMode.FollowLatestMinor =>
                candidate.Major == baseline.Major,
            _ => false,
        };
    }

    public static string Higher(string baselineVersion, string? installedVersion)
    {
        if (!TryParse(installedVersion, out var installed)) return baselineVersion;
        if (!TryParse(baselineVersion, out var baseline)) return installedVersion!;

        return Compare(installed, baseline) > 0 ? installedVersion! : baselineVersion;
    }

    public static string BaselineAfterInstall(PluginAutoUpdateMode mode, string baselineVersion, string installedVersion)
    {
        if (!TryParse(installedVersion, out var installed)) return baselineVersion;
        if (!TryParse(baselineVersion, out var baseline)) return installedVersion;
        if (Compare(installed, baseline) >= 0) return installedVersion;

        var sameLine = mode switch
        {
            PluginAutoUpdateMode.FollowLatestPatch => installed.Major == baseline.Major && installed.Minor == baseline.Minor,
            PluginAutoUpdateMode.FollowLatestMinor => installed.Major == baseline.Major,
            _ => false,
        };
        return sameLine ? baselineVersion : installedVersion;
    }

    public static string? PickBestCandidate(
        PluginAutoUpdateMode mode,
        string baselineVersion,
        IEnumerable<string> candidateVersions)
    {
        if (mode == PluginAutoUpdateMode.None) return null;

        SemVer? best = null;
        string? bestRaw = null;
        foreach (var raw in candidateVersions)
        {
            if (!Permits(mode, baselineVersion, raw)) continue;
            if (!TryParse(raw, out var parsed)) continue;
            if (best == null || Compare(parsed, best.Value) > 0)
            {
                best = parsed;
                bestRaw = raw;
            }
        }

        return bestRaw;
    }

    public readonly record struct SemVer(int Major, int Minor, int Patch, string? Prerelease = null);

    public static bool TryParse(string? value, out SemVer parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim().TrimStart('v', 'V');
        var match = SemVerRegex.Match(trimmed);
        if (!match.Success) return false;

        var prereleaseGroup = match.Groups["prerelease"];
        var prerelease = prereleaseGroup.Success && !string.IsNullOrEmpty(prereleaseGroup.Value)
            ? prereleaseGroup.Value
            : null;

        parsed = new SemVer(
            int.Parse(match.Groups["major"].Value),
            int.Parse(match.Groups["minor"].Value),
            int.Parse(match.Groups["patch"].Value),
            prerelease);
        return true;
    }

    public static int Compare(SemVer left, SemVer right)
    {
        if (left.Major != right.Major) return left.Major - right.Major;
        if (left.Minor != right.Minor) return left.Minor - right.Minor;
        if (left.Patch != right.Patch) return left.Patch - right.Patch;

        var leftIsRelease = string.IsNullOrEmpty(left.Prerelease);
        var rightIsRelease = string.IsNullOrEmpty(right.Prerelease);
        if (leftIsRelease && rightIsRelease) return 0;
        if (leftIsRelease) return 1;
        if (rightIsRelease) return -1;
        return string.CompareOrdinal(left.Prerelease, right.Prerelease);
    }
}
