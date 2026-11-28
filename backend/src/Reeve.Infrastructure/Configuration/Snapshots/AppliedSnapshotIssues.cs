using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Configuration.Snapshots;

public enum AppliedSnapshotIssueSource
{
    Declaration,
    Installed,
    Unmanage
}

public sealed class AppliedSnapshotIssues(IManagedConfigurationReporter reporter)
{
    private readonly object gate = new();
    private readonly Dictionary<string, SortedDictionary<AppliedSnapshotIssueSource, string>> open = new(StringComparer.Ordinal);

    public void Set(string feature, AppliedSnapshotIssueSource source, string? reason)
    {
        lock (gate)
        {
            if (!open.TryGetValue(feature, out var reasons))
            {
                if (reason is null) return;
                reasons = open[feature] = [];
            }

            if (reason is null) reasons.Remove(source);
            else reasons[source] = reason;

            if (reasons.Count == 0)
            {
                open.Remove(feature);
                reporter.Valid(feature);
                return;
            }

            reporter.Invalid(feature, string.Join("; ", reasons.Values));
        }
    }
}
