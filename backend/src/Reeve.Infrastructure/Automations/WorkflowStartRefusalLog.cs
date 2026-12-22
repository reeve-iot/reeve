using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Automations;

internal sealed record WorkflowStart(Guid WorkflowId)
{
    public WorkflowFire? Fire { get; init; }

    public IReadOnlyDictionary<string, object?>? Inputs { get; init; }

    public Guid? ParentExecutionId { get; init; }

    public WorkflowRunObservation Observation { get; init; } = new();

    public WorkflowSubRunOutcome Outcome { get; init; } = new();
}

internal abstract record WorkflowStartAnswer
{
    private WorkflowStartAnswer()
    {
    }

    public sealed record Returned(IReadOnlyDictionary<string, object?> Outputs) : WorkflowStartAnswer;

    public sealed record Refused(WorkflowStartRefusal Refusal) : WorkflowStartAnswer;

    public sealed record Parked(Guid ExecutionId) : WorkflowStartAnswer;
}

internal sealed record WorkflowStartRefusal(Guid WorkflowId, WorkflowStartRefusalReason Reason, string Verdict, Exception Exception)
{
    public bool HasHistoryRow => Reason is WorkflowStartRefusalReason.DoesNotCompile or WorkflowStartRefusalReason.CompilationUnanswered
        or WorkflowStartRefusalReason.ValidationRefused;

    public static WorkflowStartRefusal NotAdmitted(Guid workflowId, string because) =>
        new(workflowId, WorkflowStartRefusalReason.NotAdmitted, $"not-admitted|{workflowId}|{because}",
            new Reeve.PluginAbstractions.WorkflowStartRefusedException(
                workflowId, WorkflowStartRefusalReason.NotAdmitted, $"Workflow '{workflowId}' was not started: {because}.", null));

    public static WorkflowStartRefusal? Of(Guid workflowId, Exception thrown) => thrown switch
    {
        WorkflowDoesNotCompileException refused => new(workflowId, WorkflowStartRefusalReason.DoesNotCompile,
            $"did-not-compile|{refused.WorkflowId}|{refused.WorkflowVersionId}|"
            + string.Join("|", refused.Diagnostics.Select(d =>
                $"{d.RuleId}@{string.Join('/', d.CanvasPath)}/{d.NodeId}.{d.PortName}:{d.Message}")),
            thrown),
        WorkflowCompilationUnansweredException unanswered => new(workflowId, WorkflowStartRefusalReason.CompilationUnanswered,
            $"compilation-unanswered|{unanswered.WorkflowId}|{unanswered.WorkflowVersionId}|"
            + unanswered.InnerException?.GetType().FullName,
            thrown),
        WorkflowStartFindingsException found => new(workflowId, WorkflowStartRefusalReason.ValidationRefused,
            $"validation-refused|{found.WorkflowId}|{found.WorkflowVersionId}|{found.Reason}|"
            + string.Join("|", found.Findings.Select(f => $"{f.Code}@{f.NodeId}.{f.Port}.{f.Parameter}:{f.Message}")),
            thrown),
        WorkflowValidationException notRunnable => new(workflowId, WorkflowStartRefusalReason.NotRunnable,
            $"not-runnable|{workflowId}|{notRunnable.Message}", thrown),
        WorkflowScriptingPermissionException => new(workflowId, WorkflowStartRefusalReason.OwnerMayNotScript,
            $"owner-may-not-script|{workflowId}", thrown),
        WorkflowNotFoundException => new(workflowId, WorkflowStartRefusalReason.WorkflowNotFound,
            $"workflow-not-found|{workflowId}", thrown),
        WorkflowConcurrencyException full => new(workflowId, WorkflowStartRefusalReason.QueueFull,
            $"queue-full|{workflowId}|{full.Mode}|{full.Outcome}", thrown),
        ReeveWorkflow.Core.Execution.WorkflowStartRefusedException { IsFault: true } => new(workflowId, WorkflowStartRefusalReason.AdmissionUnanswered,
            $"admission-unanswered|{workflowId}", thrown),
        ReeveWorkflow.Core.Execution.WorkflowStartRefusedException hostRefused => new(workflowId, WorkflowStartRefusalReason.NotRunnable,
            $"not-runnable|{workflowId}|{hostRefused.Code}", thrown),
        _ => null,
    };
}

internal sealed class WorkflowStartRefusalLog
{
    private readonly ConcurrentDictionary<Guid, string> _said = new();

    public async Task<WorkflowStartAnswer> StartAsync(
        IWorkflowEngine engine, ILogger logger, WorkflowStart start, CancellationToken cancellationToken)
    {
        var door = start.Observation.OnAdmissionDecided;
        var admitted = false;
        using var observationScope = WorkflowRunObservationScope.Push(start.Observation with
        {
            OnAdmissionDecided = decision =>
            {
                if (decision.Kind == WorkflowAdmissionDecisionKind.Admitted)
                {
                    admitted = true;
                    Admitted(start.WorkflowId);
                }

                door?.Invoke(decision);
            },
        });
        using var outcomeScope = WorkflowSubRunOutcomeScope.Push(start.Outcome);
        try
        {
            var outputs = await engine.ExecuteAsync(
                start.WorkflowId, start.Fire, start.Inputs, start.ParentExecutionId,
                cancellationToken: cancellationToken);
            return start.Outcome.RefusedBecause is { } notAdmitted
                ? new WorkflowStartAnswer.Refused(WorkflowStartRefusal.NotAdmitted(start.WorkflowId, notAdmitted))
                : new WorkflowStartAnswer.Returned(outputs);
        }
        catch (Exception thrown) when (!admitted && WorkflowStartRefusal.Of(start.WorkflowId, thrown) is not null)
        {
            var refusal = WorkflowStartRefusal.Of(start.WorkflowId, thrown)!;
            Say(logger, refusal, start.Fire?.TriggerId);
            return new WorkflowStartAnswer.Refused(refusal);
        }
    }

    public void Admitted(Guid workflowId) => _said.TryRemove(workflowId, out _);

    public void Say(ILogger logger, WorkflowStartRefusal refusal, Guid? triggerId)
    {
        var isNew = false;
        _said.AddOrUpdate(
            refusal.WorkflowId,
            _ =>
            {
                isNew = true;
                return refusal.Verdict;
            },
            (_, last) =>
            {
                isNew = !string.Equals(last, refusal.Verdict, StringComparison.Ordinal);
                return refusal.Verdict;
            });
        if (!isNew)
            return;

        const string Once = " This is not logged again for the same verdict until a start of the workflow is admitted.";
        switch (refusal.Exception)
        {
            case WorkflowDoesNotCompileException refused:
                logger.LogWarning(
                    "Workflow {WorkflowId} (trigger {TriggerId}) was not started: version {VersionId} of workflow "
                    + "{RefusedWorkflowId} does not compile, {ProblemCount} problem(s), the first {RuleId}: {Problem}. "
                    + "Each refused start is in the run history." + Once,
                    refusal.WorkflowId, triggerId, refused.WorkflowVersionId, refused.WorkflowId, refused.Diagnostics.Count,
                    refused.Diagnostics[0].RuleId, refused.Diagnostics[0].Message);
                break;
            case WorkflowCompilationUnansweredException unanswered:
                logger.LogWarning(
                    "Workflow {WorkflowId} (trigger {TriggerId}) was not started: whether version {VersionId} of "
                    + "workflow {JudgedWorkflowId} compiles could not be answered ({FaultType}). A later start may "
                    + "succeed; each refused start is in the run history." + Once,
                    refusal.WorkflowId, triggerId, unanswered.WorkflowVersionId, unanswered.WorkflowId,
                    unanswered.InnerException?.GetType().Name);
                break;
            case WorkflowStartFindingsException found:
                logger.LogWarning(
                    "Workflow {WorkflowId} (trigger {TriggerId}) was not started ({Reason}) against version {VersionId}: "
                    + "{FindingCount} finding(s), the first {Code}: {Finding}. Each refused start is in the run history." + Once,
                    refusal.WorkflowId, triggerId, found.Reason, found.WorkflowVersionId, found.Findings.Count,
                    found.Findings[0].Code, found.Findings[0].Message);
                break;
            default:
                logger.LogWarning(
                    "Workflow {WorkflowId} (trigger {TriggerId}) was not started ({Reason}): {Refusal} No run history "
                    + "row is written for such a start, so this line is its trace." + Once,
                    refusal.WorkflowId, triggerId, refusal.Reason, refusal.Exception.Message);
                break;
        }
    }
}
