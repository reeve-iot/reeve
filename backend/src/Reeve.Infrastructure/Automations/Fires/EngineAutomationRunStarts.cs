using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Automations.Fires;

internal sealed partial class EngineAutomationRunStarts(
    IWorkflowEngine engine,
    DroppedPayloadKeyNotes notes,
    IHostApplicationLifetime lifetime,
    ILogger<EngineAutomationRunStarts> logger) : IAutomationRunStarts, IHostedService
{
    internal const int MaxRunning = 32;

    private static readonly ActivitySource Source = new(WorkflowTelemetryNames.ActivitySource);

    private readonly WorkflowStartRefusalLog _refusals = new();
    private readonly CancellationToken _stopping = lifetime.ApplicationStopping;

    [SingleNodeState("The limit on the runs one replica executes at once; every replica has its own.")]
    private readonly SemaphoreSlim _places = new(MaxRunning, MaxRunning);

    [SingleNodeState("The runs this process executes, so that its stop can wait for them.")]
    private readonly ConcurrentDictionary<Task, byte> _running = new();

    public async Task<WorkflowAdmissionDecision> StartAsync(AutomationRunStart start, CancellationToken cancellationToken)
    {
        await TakePlaceAsync(cancellationToken);

        var decided = new TaskCompletionSource<WorkflowAdmissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = Task.Run(() => RunAsync(start, decided), CancellationToken.None);
        _running[run] = 0;
        _ = run.ContinueWith(
            static (done, running) => ((ConcurrentDictionary<Task, byte>)running!).TryRemove(done, out _), _running, TaskScheduler.Default);

        return await decided.Task.WaitAsync(cancellationToken);
    }

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.WhenAll(_running.Keys).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("The shutdown time was used up while {Count} automation run(s) were still ending.", _running.Count);
        }
    }

    private async Task TakePlaceAsync(CancellationToken cancellationToken)
    {
        using var callerOrHost = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping);
        try
        {
            await _places.WaitAsync(callerOrHost.Token);
        }
        catch (OperationCanceledException stopped) when (_stopping.IsCancellationRequested)
        {
            throw Stopped(stopped);
        }
    }

    private async Task RunAsync(AutomationRunStart start, TaskCompletionSource<WorkflowAdmissionDecision> decided)
    {
        try
        {
            using var activity = Source.StartActivity("trigger.run");
            activity?.SetTag("automation.id", start.AutomationId.ToString());
            activity?.SetTag("trigger.id", start.TriggerId.ToString());

            var ran = new WorkflowSubRunOutcome();
            var answer = await _refusals.StartAsync(engine, logger, WorkflowStartOf(start, ran, decided), _stopping);
            if (answer is WorkflowStartAnswer.Refused refused)
            {
                Decide(decided, refused.Refusal);
            }

            if (start.DroppedKeys is { } dropped && ran.Reported)
            {
                await notes.NoteInStartedRunAsync(ran.ExecutionLogId, start.TriggerId, dropped, _stopping);
            }
        }
        catch (Exception ex) when (!decided.Task.IsCompleted)
        {
            decided.SetException(_stopping.IsCancellationRequested ? Stopped(ex) : ex);
        }
        catch (Exception ex)
        {
            LogRunFailed(start, ex);
        }
        finally
        {
            _places.Release();
        }
    }

    private static WorkflowStart WorkflowStartOf(
        AutomationRunStart start, WorkflowSubRunOutcome ran, TaskCompletionSource<WorkflowAdmissionDecision> decided) =>
        new(start.WorkflowId)
        {
            Fire = new WorkflowFire
            {
                AutomationId = start.AutomationId,
                TriggerId = start.TriggerId,
                FiredAtUtc = start.OccurredAtUtc,
                Payload = start.Payload ?? WorkflowFire.EmptyPayload,
            },
            Inputs = string.IsNullOrWhiteSpace(start.InputParametersJson)
                ? null
                : JsonSerializer.Deserialize<Dictionary<string, object?>>(start.InputParametersJson),
            Outcome = ran,
            Observation = new WorkflowRunObservation
            {
                RecordLogEntries = start.RecordLogEntries,
                OnAdmissionDecided = decision =>
                {
                    if (decision.Kind != WorkflowAdmissionDecisionKind.Failed)
                    {
                        decided.TrySetResult(decision);
                    }
                },
            },
        };

    private static void Decide(TaskCompletionSource<WorkflowAdmissionDecision> decided, WorkflowStartRefusal refusal)
    {
        if (refusal.Reason is WorkflowStartRefusalReason.CompilationUnanswered or WorkflowStartRefusalReason.AdmissionUnanswered)
        {
            decided.TrySetException(refusal.Exception);
            return;
        }

        decided.TrySetResult(new WorkflowAdmissionDecision(refusal.WorkflowId, WorkflowAdmissionDecisionKind.Refused)
        {
            Exception = refusal.Exception,
        });
    }

    private static InvalidOperationException Stopped(Exception inner) =>
        new("This replica is stopping, so it starts no more automations.", inner);

    private void LogRunFailed(AutomationRunStart start, Exception failure)
    {
        switch (failure)
        {
            case OperationCanceledException when _stopping.IsCancellationRequested:
                break;
            case WorkflowRunCancelledException:
                LogRunCancelled(logger, start.WorkflowId, start.TriggerId);
                break;
            case WorkflowRunTimedOutException timedOut:
                LogRunTimedOut(logger, start.WorkflowId, start.TriggerId, timedOut.TimeoutSeconds);
                break;
            case var _ when RemovedTargetRunFailure.Of(failure) is { } removed:
                logger.LogWarning("Workflow {WorkflowId} for trigger {TriggerId} failed at node {NodeId}: {Reason} Re-point or remove the reference in the automation, or in the scene it activates.",
                    start.WorkflowId, start.TriggerId, removed.NodeId, removed.Message);
                break;
            case var _ when OfflineTargetRunFailure.Of(failure) is { } offline:
                logger.LogWarning("Workflow {WorkflowId} for trigger {TriggerId} failed at node {NodeId}: {Reason}",
                    start.WorkflowId, start.TriggerId, offline.NodeId, offline.Message);
                break;
            default:
                logger.LogError(failure, "Error executing workflow {WorkflowId} for trigger {TriggerId}.", start.WorkflowId, start.TriggerId);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Workflow {WorkflowId} for trigger {TriggerId} was cancelled before it finished.")]
    private static partial void LogRunCancelled(ILogger logger, Guid workflowId, Guid triggerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Workflow {WorkflowId} for trigger {TriggerId} was stopped by its timeout of {TimeoutSeconds} seconds.")]
    private static partial void LogRunTimedOut(ILogger logger, Guid workflowId, Guid triggerId, int? timeoutSeconds);
}
