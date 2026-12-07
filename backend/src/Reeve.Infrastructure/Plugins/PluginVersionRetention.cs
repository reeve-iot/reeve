using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Plugins;

internal readonly record struct PluginRetentionDecision(IReadOnlyList<string> Keep, IReadOnlyList<string> Delete);

internal static class PluginVersionRetention
{
    internal static PluginRetentionDecision Decide(IEnumerable<string> onDisk, string target, string? replaced)
    {
        var names = onDisk.Distinct(StringComparer.Ordinal).ToList();
        if (string.IsNullOrWhiteSpace(replaced)
            || string.Equals(target, replaced, StringComparison.Ordinal)
            || !SemVer.TryParse(target, out _)
            || !SemVer.TryParse(replaced, out var replacedVersion))
        {
            return new PluginRetentionDecision(names, []);
        }

        string? oneBefore = null;
        SemVer oneBeforeVersion = default;
        foreach (var name in names)
        {
            if (string.Equals(name, target, StringComparison.Ordinal)
                || string.Equals(name, replaced, StringComparison.Ordinal)
                || !SemVer.TryParse(name, out var version)
                || version.CompareTo(replacedVersion) >= 0)
            {
                continue;
            }

            if (oneBefore is null || version.CompareTo(oneBeforeVersion) > 0)
            {
                (oneBefore, oneBeforeVersion) = (name, version);
            }
        }

        var keep = new List<string>();
        var delete = new List<string>();
        foreach (var name in names)
        {
            var kept = string.Equals(name, target, StringComparison.Ordinal)
                || string.Equals(name, replaced, StringComparison.Ordinal)
                || string.Equals(name, oneBefore, StringComparison.Ordinal)
                || !SemVer.TryParse(name, out _);
            (kept ? keep : delete).Add(name);
        }

        return new PluginRetentionDecision(keep, delete);
    }

    internal static string? ReplacedVersion(Func<TypeRuntimeState> readState, string target)
    {
        try
        {
            var state = readState();
            return state.State is ReplicaTypeState.LoadedAt or ReplicaTypeState.LoadedAtNeedsRestart
                       or ReplicaTypeState.RegisteredAtNothingRunning
                   && !string.IsNullOrWhiteSpace(state.Version)
                   && !string.Equals(state.Version, target, StringComparison.Ordinal)
                ? state.Version
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
