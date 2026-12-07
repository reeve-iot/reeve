using System.Text.RegularExpressions;
using Reeve.Application.Versioning;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Cluster.HostWindow;

public static partial class HostWindowDecision
{
    public static WindowVerdict Decide(IReadOnlyCollection<WindowMember> others, string ownVersion, string? rollFrom)
    {
        SemVer? from = string.IsNullOrWhiteSpace(rollFrom) ? null : ParseCore(rollFrom);
        var outside = others
            .Where(member => from is { } floor ? !IsAtLeast(member.Version, floor) : !string.Equals(member.Version, ownVersion, StringComparison.Ordinal))
            .OrderBy(member => member.ReplicaId, StringComparer.Ordinal)
            .ToList();
        if (outside.Count == 0)
        {
            return WindowVerdict.Admit;
        }

        var first = outside[0];
        var window = from is null
            ? $"this build, {ownVersion}, runs beside itself only"
            : $"this build, {ownVersion}, runs beside builds from {rollFrom!.Trim()}";
        var more = outside.Count > 1 ? $", and {outside.Count - 1} more" : string.Empty;
        return WindowVerdict.Refuse(
            $"Replica '{first.ReplicaId}' runs {first.Version} ({first.State}) and holds a lease{more}; {window}.");
    }

    private static SemVer ParseCore(string rollFrom)
    {
        var trimmed = rollFrom.Trim();
        if (!CorePattern().IsMatch(trimmed) || !SemVer.TryParse(trimmed, out var core))
        {
            throw new ArgumentException($"ReeveRollFrom '{rollFrom}' is not a plain X.Y.Z version.", nameof(rollFrom));
        }

        return core;
    }

    private static bool IsAtLeast(string version, SemVer floor) => SemVer.TryParse(version, out var parsed) && parsed >= floor;

    [GeneratedRegex(@"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$")]
    private static partial Regex CorePattern();
}
