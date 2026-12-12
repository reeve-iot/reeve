using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Helpers;

internal sealed record DependentVersionFacts(
    Guid VersionId,
    Guid WorkflowId,
    string WorkflowName,
    int VersionNumber,
    bool IsCurrent,
    bool IsDraft,
    bool ReadsHelper,
    bool WritesHelper,
    IReadOnlyList<string> CompileDiagnostics,
    bool CompileUnanswered,
    int UnfinishedRuns,
    int ParkedSuspensions,
    bool IncrementsHelper = false,
    bool WaitsOnComparingTrigger = false);

internal sealed record ComparingTriggerFacts(Guid TriggerId, string Automation);

internal sealed record ReadingHelperFacts(string Name, string? Refusal, bool Untyped = false);

internal static class HelperTypeChangeDecision
{
    public static IReadOnlyList<HelperTypeChangeBlocker> Decide(
        IReadOnlyCollection<DependentVersionFacts> versions, IReadOnlyCollection<ReadingHelperFacts> readers,
        bool termChanges = true, IReadOnlyCollection<string>? unreadableRows = null,
        IReadOnlyCollection<ComparingTriggerFacts>? triggers = null)
    {
        var blockers = new List<HelperTypeChangeBlocker>();
        foreach (var version in versions.Where(v => v.ReadsHelper || v.WritesHelper || v.IncrementsHelper || v.WaitsOnComparingTrigger))
        {
            AddVersionBlockers(blockers, version, termChanges);
        }

        blockers.AddRange((triggers ?? []).Select(t =>
            new HelperTypeChangeBlocker(HelperTypeChangeBlocker.StateChangeTrigger, $"automation {t.Automation} (trigger {t.TriggerId})",
                "A state-change trigger compares the helper's value (fromValue or toValue), written as text of the old type.")));
        blockers.AddRange((unreadableRows ?? []).Select(row =>
            new HelperTypeChangeBlocker(HelperTypeChangeBlocker.UnreadableRunRow, row,
                "It cannot be read, so the versions or values it names are unknown.")));
        if (!termChanges)
            return blockers;
        blockers.AddRange(readers.Where(r => r.Untyped).Select(r =>
            new HelperTypeChangeBlocker(HelperTypeChangeBlocker.ReadingHelperHasNoResultType, $"helper {r.Name}",
                "It declares no result type, so whether it still types cannot be judged.")));
        blockers.AddRange(readers.Where(r => !r.Untyped && r.Refusal is not null).Select(r =>
            new HelperTypeChangeBlocker(HelperTypeChangeBlocker.ReadingHelperDoesNotType, $"helper {r.Name}", r.Refusal!)));
        return blockers;
    }

    private static void AddVersionBlockers(List<HelperTypeChangeBlocker> blockers, DependentVersionFacts version, bool termChanges)
    {
        var subject = $"{version.WorkflowName} (version {version.VersionNumber}{Role(version)})";
        if (version.UnfinishedRuns > 0)
            blockers.Add(new(HelperTypeChangeBlocker.UnfinishedRun, subject,
                $"{version.UnfinishedRuns} unfinished run(s) were started under this version and hold values stored under the old type."));
        if (version.ParkedSuspensions > 0)
            blockers.Add(new(HelperTypeChangeBlocker.ParkedSuspension, subject,
                $"{version.ParkedSuspensions} parked suspension(s) of this version hold values stored under the old type."));
        if (version.WritesHelper)
            blockers.Add(new(HelperTypeChangeBlocker.SetHelperValueNode, subject,
                "A SetHelperValue node names the helper, and the value it writes is meant for the old type."));
        if (version.IncrementsHelper)
            blockers.Add(new(HelperTypeChangeBlocker.IncrementHelperNode, subject,
                "An IncrementHelper node names the helper, and only a counter can be incremented."));
        if (version.WaitsOnComparingTrigger)
            blockers.Add(new(HelperTypeChangeBlocker.WaitForTriggerNode, subject,
                "A WaitForTrigger node waits on a state-change trigger of the helper that compares a value, and the trigger would compare the old text."));
        if (termChanges && (version.IsCurrent || version.IsDraft) && (version.CompileUnanswered || version.CompileDiagnostics.Count > 0))
            blockers.Add(new(HelperTypeChangeBlocker.VersionDoesNotCompile, subject,
                version.CompileUnanswered
                    ? "Whether this version compiles could not be answered."
                    : $"It does not compile against the new type: {string.Join("; ", version.CompileDiagnostics)}"));
    }

    private static string Role(DependentVersionFacts version) =>
        (version.IsCurrent, version.IsDraft) switch
        {
            (true, true) => ", current and draft",
            (true, false) => ", current",
            (false, true) => ", draft",
            _ => string.Empty,
        };
}
