#pragma warning disable RWMACHINE001
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Workflows.Starts;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Fires;

internal sealed partial class FrontDoorAutomationRunStarts(
    IWorkflowStarts starts,
    DroppedPayloadKeyNotes notes,
    ILogger<FrontDoorAutomationRunStarts> logger) : IAutomationRunStarts
{
    private static readonly ActivitySource Source = new(WorkflowTelemetryNames.ActivitySource);

    private readonly WorkflowStartRefusalLog _refusals = new();

    public async Task<AutomationFireResult> StartAsync(AutomationRunStart start, CancellationToken cancellationToken)
    {
        using var activity = Source.StartActivity("trigger.run");
        activity?.SetTag("automation.id", start.AutomationId.ToString());
        activity?.SetTag("trigger.id", start.TriggerId.ToString());

        WorkflowStartResult result;
        try
        {
            result = await starts.StartAsync(CommandOf(start), cancellationToken);
        }
        catch (WorkflowStartUnansweredException unanswered) when (unanswered.Kind == WorkflowStartUnansweredKind.Undecided)
        {
            LogStartUndecided(logger, unanswered, start.WorkflowId, unanswered.ExecutionId, start.TriggerId);
            return AutomationFireResult.Queued;
        }
        catch (Exception thrown) when (WorkflowStartRefusal.Of(start.WorkflowId, thrown) is not null)
        {
            var refusal = WorkflowStartRefusal.Of(start.WorkflowId, thrown)!;
            _refusals.Say(logger, refusal, start.TriggerId);
            if (refusal.Reason is WorkflowStartRefusalReason.CompilationUnanswered or WorkflowStartRefusalReason.AdmissionUnanswered)
            {
                throw;
            }

            return AutomationFireResult.NotStarted;
        }

        return await AnswerAsync(start, result);
    }

    private async Task<AutomationFireResult> AnswerAsync(AutomationRunStart start, WorkflowStartResult result)
    {
        if (result is WorkflowStartResult.NotStarted refused)
        {
            _refusals.Say(
                logger,
                WorkflowStartRefusal.NotAdmitted(start.WorkflowId, $"{refused.Outcome} ({refused.Reason})"),
                start.TriggerId);
            return AutomationFireResult.NotStarted;
        }

        _refusals.Admitted(start.WorkflowId);
        switch (result)
        {
            case WorkflowStartResult.Started started:
                if (start.DroppedKeys is { } dropped)
                {
                    await notes.NoteInStartedRunAsync(started.ExecutionId, start.TriggerId, dropped, CancellationToken.None);
                }

                return AutomationFireResult.Started;
            case WorkflowStartResult.Queued or WorkflowStartResult.RestartPending:
                return AutomationFireResult.Queued;
            case WorkflowStartResult.Cancelled:
                return AutomationFireResult.NotStarted;
            default:
                throw new InvalidOperationException($"Unknown workflow start result {result}.");
        }
    }

    private static WorkflowStartCommand CommandOf(AutomationRunStart start) => new(start.WorkflowId)
    {
        Fire = new WorkflowFire
        {
            AutomationId = start.AutomationId,
            TriggerId = start.TriggerId,
            FiredAtUtc = start.OccurredAtUtc,
            Payload = start.Payload ?? WorkflowFire.EmptyPayload,
        },
        Arguments = string.IsNullOrWhiteSpace(start.InputParametersJson)
            ? new Dictionary<string, object?>()
            : JsonSerializer.Deserialize<Dictionary<string, object?>>(start.InputParametersJson) ?? [],
        RecordLogEntries = start.RecordLogEntries,
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {ExecutionId} of workflow {WorkflowId} for trigger {TriggerId} is stored, and the workflow did not say whether it starts. It is decided without this fire, so the trigger is not fired again; look the run up in its history.")]
    private static partial void LogStartUndecided(ILogger logger, Exception exception, Guid workflowId, Guid executionId, Guid triggerId);
}
