using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Reeve.Application.Automations;
using Reeve.Api.Hubs;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Api.Services;

public sealed class WorkflowExecutionNotifier(
    IHubContext<WorkflowExecutionHub> hubContext,
    IWorkflowWatcherRegistry watchers,
    IOptions<WorkflowOptions> workflowOptions) : IWorkflowExecutionNotifier
{
    private readonly int _maxPayloadValueBytes = workflowOptions.Value.MaxPayloadValueBytes;
    private readonly ConditionalWeakTable<IReadOnlyDictionary<string, object?>, Lazy<JsonObject>> _sanitizedInputs = new();

    public Task NotifyNodeStartedAsync(Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken = default)
    {
        if (!watchers.HasWatchers(workflowId)) return Task.CompletedTask;
        var payload = new
        {
            ExecutionId = executionId,
            NodeId = nodeId,
            Inputs = SanitizedInputs(inputs)
        };
        return hubContext.Clients.Group(WorkflowExecutionHub.GroupName(workflowId)).SendAsync("NodeStarted", payload, cancellationToken);
    }

    public Task NotifyNodeCompletedAsync(Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs, IReadOnlyDictionary<string, object?> outputs, long durationMs, CancellationToken cancellationToken = default)
    {
        if (!watchers.HasWatchers(workflowId)) return Task.CompletedTask;
        var payload = new
        {
            ExecutionId = executionId,
            NodeId = nodeId,
            Inputs = SanitizedInputs(inputs),
            Outputs = WorkflowPayloadSanitizer.Sanitize(outputs, _maxPayloadValueBytes),
            DurationMs = durationMs
        };
        return hubContext.Clients.Group(WorkflowExecutionHub.GroupName(workflowId)).SendAsync("NodeCompleted", payload, cancellationToken);
    }

    public Task NotifyNodeFailedAsync(Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs, string error, long durationMs, CancellationToken cancellationToken = default)
    {
        if (!watchers.HasWatchers(workflowId)) return Task.CompletedTask;
        var payload = new
        {
            ExecutionId = executionId,
            NodeId = nodeId,
            Inputs = SanitizedInputs(inputs),
            Error = WorkflowPayloadSanitizer.SanitizeText(error, _maxPayloadValueBytes),
            DurationMs = durationMs
        };
        return hubContext.Clients.Group(WorkflowExecutionHub.GroupName(workflowId)).SendAsync("NodeFailed", payload, cancellationToken);
    }

    private JsonObject SanitizedInputs(IReadOnlyDictionary<string, object?> inputs) =>
        _sanitizedInputs.GetValue(inputs, values => new Lazy<JsonObject>(
            () => WorkflowPayloadSanitizer.Sanitize(values, _maxPayloadValueBytes),
            LazyThreadSafetyMode.ExecutionAndPublication)).Value;
}
