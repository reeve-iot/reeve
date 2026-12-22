using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Automations;
using Reeve.Application.Workflows;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows.Debugging;

internal sealed partial class WorkflowDebugRecorder(
    IServiceScopeFactory scopes,
    IWorkflowDebugNotifier notifier,
    IWorkflowMetrics metrics,
    ILogger<WorkflowDebugRecorder> logger)
{
    public async Task RecordAsync(Guid sessionId, IReadOnlyList<WorkflowDebugEffect> effects)
    {
        foreach (var effect in effects)
        {
            try
            {
                await ApplyAsync(sessionId, effect);
            }
            catch (Exception exception)
            {
                LogNotRecorded(logger, exception, effect.GetType().Name, sessionId);
            }
        }
    }

    public static WorkflowDebugSnapshotView View(WorkflowDebugSnapshotRecord snapshot) => new(
        snapshot.Id, snapshot.SessionId, snapshot.NodeId, snapshot.CapturedAt, "{}", null, snapshot.VariablesJson, "{}");

    private Task ApplyAsync(Guid sessionId, WorkflowDebugEffect effect)
    {
        switch (effect)
        {
            case WorkflowDebugEffect.Paused paused:
                return notifier.NotifyPausedAsync(sessionId, JsonSerializer.Serialize(View(paused.Snapshot), JsonSerializerOptions.Web));
            case WorkflowDebugEffect.Captured captured:
                return notifier.NotifySnapshotCapturedAsync(sessionId, CapturedJson(captured));
            case WorkflowDebugEffect.Resumed:
                return notifier.NotifyResumedAsync(sessionId);
            case WorkflowDebugEffect.Completed completed:
                return notifier.NotifyCompletedAsync(sessionId, completed.Status);
            case WorkflowDebugEffect.PauseLasted lasted:
                metrics.RecordDebugPauseDuration(lasted.Duration.TotalSeconds);
                return Task.CompletedTask;
            case WorkflowDebugEffect.Ended ended:
                Count(sessionId, ended.Outcome);
                return Task.CompletedTask;
            case WorkflowDebugEffect.Audited audited:
                return AuditAsync(audited);
            default:
                throw new InvalidOperationException($"Unknown debugger effect {effect.GetType().Name}.");
        }
    }

    private static string CapturedJson(WorkflowDebugEffect.Captured captured) => new JsonObject
    {
        ["nodeId"] = captured.NodeId,
        ["outputsJson"] = JsonNode.Parse(captured.OutputsJson),
    }.ToJsonString();

    private void Count(Guid sessionId, string outcome)
    {
        if (outcome == WorkflowDebugSessionOutcomes.Abandoned)
        {
            LogAbandoned(logger, sessionId);
        }

        metrics.RecordDebugSession(outcome);
    }

    private async Task AuditAsync(WorkflowDebugEffect.Audited audited)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWorkflowAuditSink>().WriteAsync(
            new WorkflowAuditEvent(audited.Kind, audited.ActorUserId, audited.SubjectId, audited.Data));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Debug session {SessionId} was paused with no command until its orphan deadline; the run is cancelled.")]
    private static partial void LogAbandoned(ILogger logger, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The effect {Effect} of debug session {SessionId} was not recorded; the session is unchanged by that.")]
    private static partial void LogNotRecorded(ILogger logger, Exception exception, string effect, Guid sessionId);
}
