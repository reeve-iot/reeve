using Reeve.Contracts;

namespace Reeve.PluginAbstractions;

/// <summary>Why a start was refused before its run existed.</summary>
public enum WorkflowStartRefusalReason
{
    /// <summary>A version the run would execute does not compile; the same start is refused until that changes.</summary>
    DoesNotCompile,

    /// <summary>Whether a version compiles could not be answered; the same start may succeed later.</summary>
    CompilationUnanswered,

    /// <summary>The workflow cannot run: no version is published, its imported references are unresolved, or it is
    /// switched off. The message says which.</summary>
    NotRunnable,

    /// <summary>The workflow holds a privileged block and its owner may not run scripts.</summary>
    OwnerMayNotScript,

    /// <summary>The workflow no longer exists.</summary>
    WorkflowNotFound,

    /// <summary>The workflow's queue is full and its overflow is set to Error.</summary>
    QueueFull,

    /// <summary>Whether the workflow may start could not be answered, so nothing ran; the same start may succeed later.</summary>
    AdmissionUnanswered,

    /// <summary>The start's arguments did not fit the workflow's parameters, or validation refused a node it would run.
    /// The refused start is in the run history with what was found.</summary>
    ValidationRefused,

    /// <summary>Admission did not start the run: safe mode, a <c>Single</c> run already in flight, or no room in the
    /// budget or the queue under a <c>Drop</c> or <c>Log</c> overflow. The message names the outcome and its reason.</summary>
    NotAdmitted,
}

/// <summary>Thrown by <see cref="IScriptHostServices.TriggerWorkflowAsync"/> when the start was refused: nothing ran.
/// A refusal over a version's compilation is the derived <see cref="WorkflowVersionRefusedException"/>.</summary>
public class WorkflowStartRefusedException : Exception
{
    /// <summary>A refusal over a version's compilation can only be built as a <see cref="WorkflowVersionRefusedException"/>,
    /// which names the version.</summary>
    public WorkflowStartRefusedException(
        Guid workflowId, WorkflowStartRefusalReason reason, string message, Exception? innerException)
        : base(message, innerException)
    {
        if (IsOverAVersion(reason) != this is WorkflowVersionRefusedException)
            throw new ArgumentException(
                $"{reason} is {(IsOverAVersion(reason) ? "" : "not ")}a refusal over a version's compilation.", nameof(reason));
        WorkflowId = workflowId;
        Reason = reason;
    }

    /// <summary>The workflow the caller asked to start.</summary>
    public Guid WorkflowId { get; }

    /// <summary>Why the start was refused.</summary>
    public WorkflowStartRefusalReason Reason { get; }

    private static bool IsOverAVersion(WorkflowStartRefusalReason reason) =>
        reason is WorkflowStartRefusalReason.DoesNotCompile or WorkflowStartRefusalReason.CompilationUnanswered;
}

/// <summary>A start refused over a version's compilation, which is in that workflow's run history.</summary>
public sealed class WorkflowVersionRefusedException : WorkflowStartRefusedException
{
    /// <summary>The refused workflow is the one asked for or one it calls; the problems are empty unless the
    /// reason is <see cref="WorkflowStartRefusalReason.DoesNotCompile"/>.</summary>
    public WorkflowVersionRefusedException(
        Guid workflowId,
        WorkflowStartRefusalReason reason,
        Guid refusedWorkflowId,
        Guid refusedVersionId,
        IReadOnlyList<CompilationDiagnosticResponse> problems,
        string message,
        Exception? innerException)
        : base(workflowId, reason, message, innerException)
    {
        ArgumentNullException.ThrowIfNull(problems);
        if ((reason == WorkflowStartRefusalReason.DoesNotCompile) != (problems.Count > 0))
            throw new ArgumentException("Problems are given exactly when the version does not compile.", nameof(problems));
        RefusedWorkflowId = refusedWorkflowId;
        RefusedVersionId = refusedVersionId;
        Problems = problems;
    }

    /// <summary>The workflow whose version was refused: the one asked for, or one it calls.</summary>
    public Guid RefusedWorkflowId { get; }

    /// <summary>The refused version.</summary>
    public Guid RefusedVersionId { get; }

    /// <summary>The compiler's findings, in its order, each with its canvas path and port; empty when the compile
    /// could not be answered.</summary>
    public IReadOnlyList<CompilationDiagnosticResponse> Problems { get; }
}

/// <summary>Thrown by <see cref="IScriptHostServices.TriggerWorkflowAsync"/> when the started workflow parked on a wait
/// (a <c>WaitForTrigger</c>, <c>WaitForProperty</c> or <c>WaitTemplate</c>, or a <c>SubWorkflow</c> whose child parked)
/// before it reached an ending. A <c>WaitForDuration</c> does not park a run a script started: it sleeps in place and the
/// script waits for it. The parked run is not over: it resumes on its own and its outputs land in its run history, not
/// in the script. Nothing is returned, because what the run had produced so far is not its result.</summary>
public sealed class WorkflowParkedException : Exception
{
    /// <summary>Names the workflow the script asked to start and the run that parked.</summary>
    public WorkflowParkedException(Guid workflowId, Guid executionId)
        : base($"Workflow '{workflowId}' parked in run '{executionId}' before it reached an ending, so it returned no outputs.")
    {
        WorkflowId = workflowId;
        ExecutionId = executionId;
    }

    /// <summary>The workflow the script asked to start.</summary>
    public Guid WorkflowId { get; }

    /// <summary>The parked run's execution id, as its run history names it.</summary>
    public Guid ExecutionId { get; }
}
