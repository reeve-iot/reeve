using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Automations.Placement;

internal sealed record FireRunStart(
    Guid AutomationId,
    Guid TriggerId,
    Guid WorkflowId,
    IReadOnlyDictionary<string, object?>? Payload,
    string? InputParametersJson,
    bool RecordLogEntries,
    string? DroppedKeys)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("AutomationId = ").Append(AutomationId)
            .Append(", TriggerId = ").Append(TriggerId)
            .Append(", WorkflowId = ").Append(WorkflowId)
            .Append(", Payload = ").Append(Payload is null ? "null" : "***")
            .Append(", InputParametersJson = ").Append(InputParametersJson is null ? "null" : "***")
            .Append(", RecordLogEntries = ").Append(RecordLogEntries);
        return true;
    }
}

internal sealed record ForwardedFireStart(
    [property: JsonRequired] IReadOnlyList<string> Pools,
    [property: JsonRequired] Guid AutomationId,
    [property: JsonRequired] Guid TriggerId,
    [property: JsonRequired] Guid WorkflowId,
    JsonElement? Payload,
    string? InputParametersJson,
    bool RecordLogEntries,
    string? DroppedKeys)
{
    public static ForwardedFireStart Of(IReadOnlyList<string> pools, FireRunStart start) => new(
        pools, start.AutomationId, start.TriggerId, start.WorkflowId, ForwardedFirePayload.Write(start.Payload),
        start.InputParametersJson, start.RecordLogEntries, start.DroppedKeys);

    public FireRunStart ToStart() => new(
        AutomationId, TriggerId, WorkflowId, ForwardedFirePayload.Read(Payload), InputParametersJson, RecordLogEntries, DroppedKeys);

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Pools = [").AppendJoin(", ", Pools).Append(']')
            .Append(", AutomationId = ").Append(AutomationId)
            .Append(", TriggerId = ").Append(TriggerId)
            .Append(", WorkflowId = ").Append(WorkflowId);
        return true;
    }
}

internal sealed record ForwardedStartAnswer(
    [property: JsonRequired] string Status,
    string? Declined,
    string? Admission)
{
    public const string Decided = "decided";

    public const string Declining = "declined";

    public static ForwardedStartAnswer DecidedAs(string? admission) => new(Decided, null, admission);

    public static ForwardedStartAnswer DeclinedBecause(string reason) => new(Declining, reason, null);
}

public static class ForwardedStartDeclines
{
    public const string Unreadable = "unreadable";

    public const string Fenced = "fenced";

    public const string NotHost = "not-host";

    public const string QueueFull = "queue-full";
}

internal static class ForwardedFirePayload
{
    public static JsonElement? Write(IReadOnlyDictionary<string, object?>? payload) =>
        payload is null ? null : JsonSerializer.SerializeToElement(payload, WorkflowGraphHelpers.JsonOptions);

    public static IReadOnlyDictionary<string, object?>? Read(JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } written)
            return null;

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in written.EnumerateObject())
            values[property.Name] = ValueOf(property.Value);
        return values;
    }

    private static object? ValueOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number when value.TryGetInt64(out var whole) => whole,
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => value.Clone(),
    };
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(ForwardedFireStart))]
[JsonSerializable(typeof(ForwardedStartAnswer))]
internal sealed partial class FireStartJson : JsonSerializerContext;
