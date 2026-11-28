using Reeve.Contracts;
using Editor = ReeveWorkflow.Editor;

namespace Reeve.Infrastructure.Automations;

internal static class WorkflowSaveOutcomes
{
    public static WorkflowSaveOutcome Of(Editor.WorkflowEditResult result, bool publishAsked, bool judgedUnlessRefused)
    {
        if (result.VersionPublished)
            return WorkflowSaveOutcome.Published;
        if (result.VersionId is null)
            return result.Workflow.DraftVersionId is null ? WorkflowSaveOutcome.Unchanged : WorkflowSaveOutcome.DraftUnchanged;
        if (result.Diagnostics.Count > 0)
            return WorkflowSaveOutcome.DraftDoesNotCompile;
        if (publishAsked)
            return WorkflowSaveOutcome.PublishDeferred;
        return judgedUnlessRefused && result.Fault is null && !result.PublishDeferred
            ? WorkflowSaveOutcome.DraftCompiles
            : WorkflowSaveOutcome.DraftNotJudged;
    }
}
