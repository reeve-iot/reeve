using Microsoft.AspNetCore.SignalR;
using Reeve.Api.Hubs;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;

namespace Reeve.Api.Services;

public sealed class WorkflowDebugNotifier(
    IHubContext<WorkflowDebugHub> hubContext,
    IOptions<WorkflowOptions> workflowOptions) : IWorkflowDebugNotifier
{
    private readonly int _maxPayloadValueBytes = workflowOptions.Value.MaxPayloadValueBytes;
    private const int MaxSnapshotBytes = 1024 * 1024;

    public Task NotifyPausedAsync(Guid sessionId, string snapshotJson, CancellationToken cancellationToken = default)
    {
        snapshotJson = SanitizeSnapshot(snapshotJson);
        return hubContext.Clients
            .Group(WorkflowDebugHub.GroupName(sessionId.ToString()))
            .SendAsync("Paused", snapshotJson, cancellationToken);
    }

    public Task NotifyResumedAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        return hubContext.Clients
            .Group(WorkflowDebugHub.GroupName(sessionId.ToString()))
            .SendAsync("Resumed", cancellationToken);
    }

    public Task NotifyCompletedAsync(Guid sessionId, string status, CancellationToken cancellationToken = default)
    {
        return hubContext.Clients
            .Group(WorkflowDebugHub.GroupName(sessionId.ToString()))
            .SendAsync("Completed", status, cancellationToken);
    }

    public Task NotifySnapshotCapturedAsync(Guid sessionId, string snapshotJson, CancellationToken cancellationToken = default)
    {
        snapshotJson = SanitizeSnapshot(snapshotJson);
        return hubContext.Clients
            .Group(WorkflowDebugHub.GroupName(sessionId.ToString()))
            .SendAsync("SnapshotCaptured", snapshotJson, cancellationToken);
    }

    private string SanitizeSnapshot(string snapshotJson)
    {
        try
        {
            if (System.Text.Encoding.UTF8.GetByteCount(snapshotJson) > MaxSnapshotBytes) return "{}";
            var snapshot = JsonNode.Parse(snapshotJson) as JsonObject;
            if (snapshot is null) return "{}";
            foreach (var pair in snapshot.ToArray())
            {
                if (pair.Key.Equals("InputsJson", StringComparison.OrdinalIgnoreCase)
                    || pair.Key.Equals("OutputsJson", StringComparison.OrdinalIgnoreCase)
                    || pair.Key.Equals("VariablesJson", StringComparison.OrdinalIgnoreCase))
                    snapshot[pair.Key] = SanitizeOutput(pair.Value);
            }
            return snapshot.ToJsonString();
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return "{}";
        }
    }

    private JsonNode SanitizeOutput(JsonNode? value)
    {
        try
        {
            if (value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var json))
            {
                if (Encoding.UTF8.GetByteCount(json) > MaxSnapshotBytes) return JsonValue.Create("***")!;
                var parsed = JsonNode.Parse(json);
                if (parsed is not JsonObject obj || IsTruncated(obj)) return JsonValue.Create("***")!;
                return JsonValue.Create(WorkflowPayloadSanitizer.SanitizeJsonObject(json, _maxPayloadValueBytes))!;
            }
            if (value is JsonObject objectValue)
            {
                if (IsTruncated(objectValue)) return JsonValue.Create("***")!;
                var sanitized = WorkflowPayloadSanitizer.SanitizeJsonObject(objectValue.ToJsonString(), _maxPayloadValueBytes);
                return JsonNode.Parse(sanitized)!;
            }
            return JsonValue.Create("***")!;
        }
        catch (JsonException)
        {
            return JsonValue.Create("***")!;
        }
    }

    private static bool IsTruncated(JsonObject value) => value.Any(pair =>
        pair.Key.Equals("_truncated", StringComparison.OrdinalIgnoreCase)
        && pair.Value is JsonValue flag && flag.TryGetValue<bool>(out var truncated) && truncated);
}
