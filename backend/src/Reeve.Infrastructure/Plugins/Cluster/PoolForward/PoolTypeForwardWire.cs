using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed record PoolTypeForwardRequest(
    [property: JsonRequired] string Build,
    [property: JsonRequired] string PoolId,
    Guid PoolReplicaId,
    [property: JsonRequired] string PluginTypeId,
    [property: JsonRequired] string Operation,
    [property: JsonRequired] JsonElement Body,
    long DeadlineMilliseconds,
    ReplicaProcess? Forwarder = null,
    Guid CallId = default,
    PoolTypeForwardRun? Run = null)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("PoolId = ").Append(PoolId)
            .Append(", PluginTypeId = ").Append(PluginTypeId)
            .Append(", Operation = ").Append(Operation)
            .Append(", Body = ***")
            .Append(", Run = ").Append(Run is null ? "null" : Run.ToString());
        return true;
    }
}

internal sealed record PoolTypeForwardRun(
    [property: JsonRequired] Guid OwnerUserId,
    [property: JsonRequired] Guid ExecutionId,
    [property: JsonRequired] IReadOnlyList<Guid> TriggerChain)
{
    public static PoolTypeForwardRun Of(PooledRunContext run) => new(run.OwnerUserId, run.ExecutionId, [.. run.TriggerChain]);

    public PooledRunContext? ToContext() =>
        TriggerChain is null ? null : new(OwnerUserId, ExecutionId, ImmutableStack.CreateRange(TriggerChain.Reverse()));

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("OwnerUserId = ").Append(OwnerUserId)
            .Append(", ExecutionId = ").Append(ExecutionId)
            .Append(", TriggerChain = [").AppendJoin(", ", TriggerChain).Append(']');
        return true;
    }
}

internal sealed record PoolTypeAlertRequest(
    [property: JsonRequired] string SubscriberName,
    [property: JsonRequired] JsonElement Delivery);

internal sealed record PoolTypeAlertAnswer([property: JsonRequired] string Outcome);

internal sealed record PoolTypeAssignRequest(
    [property: JsonRequired] Guid ActorUserId,
    [property: JsonRequired, JsonConverter(typeof(CallerNameConverter))] CapabilityCaller Caller);

internal sealed class CallerNameConverter() : JsonStringEnumConverter<CapabilityCaller>(allowIntegerValues: false);

internal sealed record PoolTypeAssignAnswer;

internal sealed record RevealCallbackRequest([property: JsonRequired] string Input);

internal sealed record RevealCallbackAnswer(
    IReadOnlyDictionary<string, string>? Values,
    string? Code,
    string? Message,
    bool Workflow)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Values = ").Append(Values is null ? "null" : "[" + string.Join(", ", Values.Keys) + "]")
            .Append(", Code = ").Append(Code)
            .Append(", Workflow = ").Append(Workflow);
        return true;
    }
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PoolTypeForwardRequest))]
[JsonSerializable(typeof(PoolTypeForwardRun))]
[JsonSerializable(typeof(PoolTypeAlertRequest))]
[JsonSerializable(typeof(PoolTypeAlertAnswer))]
[JsonSerializable(typeof(PoolTypeAssignRequest))]
[JsonSerializable(typeof(PoolTypeAssignAnswer))]
[JsonSerializable(typeof(RevealCallbackRequest))]
[JsonSerializable(typeof(RevealCallbackAnswer))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class PoolTypeForwardJsonContext : JsonSerializerContext;

internal static class PoolTypeForwardOperations
{
    public const string BlockExecute = "block.execute";

    public const string AlertDeliver = "alert.deliver";

    public const string PoolAssign = "pool.assign";
}

internal static class PoolTypeForwardCodes
{
    public const string RequestTooLarge = "forward_request_too_large";

    public const string ResponseTooLarge = "forward_response_too_large";
}

internal static class PoolTypeAlertOutcomes
{
    public const string Queued = "queued";

    public const string Full = "full";

    public const string NoSlot = "no-slot";
}

internal static class PoolTypeForwardWire
{
    public const string Kind = "plugin.pool-type-forward";

    public static string WriteRequest(PoolTypeForwardRequest request) =>
        PoolForwardWire.Write(request, PoolTypeForwardJsonContext.Default.PoolTypeForwardRequest);

    public static PoolTypeForwardRequest ReadRequest(string payload)
    {
        var request = JsonSerializer.Deserialize(payload, PoolTypeForwardJsonContext.Default.PoolTypeForwardRequest)
            ?? throw new JsonException("A pool type forward carried no request.");
        return string.IsNullOrEmpty(request.Build) || string.IsNullOrEmpty(request.PoolId) || string.IsNullOrEmpty(request.PluginTypeId)
            || string.IsNullOrEmpty(request.Operation) || request.PoolReplicaId == Guid.Empty || request.DeadlineMilliseconds <= 0
            ? throw new JsonException("A pool type forward does not name its pool, plugin type, operation and deadline.")
            : request;
    }

    public static JsonElement WriteRevealRequest(RevealCallbackRequest request) =>
        JsonSerializer.SerializeToElement(request, PoolTypeForwardJsonContext.Default.RevealCallbackRequest);

    public static RevealCallbackRequest ReadRevealRequest(JsonElement body) =>
        body.Deserialize(PoolTypeForwardJsonContext.Default.RevealCallbackRequest)
            ?? throw new JsonException("A reveal callback carried no request.");

    public static string WriteRevealAnswer(RevealCallbackAnswer answer) =>
        PoolForwardWire.Write(answer, PoolTypeForwardJsonContext.Default.RevealCallbackAnswer);

    public static RevealCallbackAnswer ReadRevealAnswer(string body) =>
        JsonSerializer.Deserialize(body, PoolTypeForwardJsonContext.Default.RevealCallbackAnswer)
            ?? throw new JsonException("A reveal callback answer was empty.");

    public static JsonElement WriteAlertRequest(PoolTypeAlertRequest request) =>
        JsonSerializer.SerializeToElement(request, PoolTypeForwardJsonContext.Default.PoolTypeAlertRequest);

    public static PoolTypeAlertRequest ReadAlertRequest(JsonElement body) =>
        body.Deserialize(PoolTypeForwardJsonContext.Default.PoolTypeAlertRequest)
            ?? throw new JsonException("A forwarded alert delivery carried no request.");

    public static JsonElement WriteAlertAnswer(PoolTypeAlertAnswer answer) =>
        JsonSerializer.SerializeToElement(answer, PoolTypeForwardJsonContext.Default.PoolTypeAlertAnswer);

    public static PoolTypeAlertAnswer ReadAlertAnswer(JsonElement body) =>
        body.Deserialize(PoolTypeForwardJsonContext.Default.PoolTypeAlertAnswer)
            ?? throw new JsonException("A forwarded alert delivery was answered with an empty answer.");

    public static JsonElement WriteAssignRequest(PoolTypeAssignRequest request) =>
        JsonSerializer.SerializeToElement(request, PoolTypeForwardJsonContext.Default.PoolTypeAssignRequest);

    public static PoolTypeAssignRequest ReadAssignRequest(JsonElement body)
    {
        var request = body.Deserialize(PoolTypeForwardJsonContext.Default.PoolTypeAssignRequest);
        return request is null || request.ActorUserId == Guid.Empty
            ? throw new JsonException("A forwarded assignment carried no actor.")
            : request;
    }

    public static JsonElement WriteAssignAnswer() =>
        JsonSerializer.SerializeToElement(new PoolTypeAssignAnswer(), PoolTypeForwardJsonContext.Default.PoolTypeAssignAnswer);

    public static PoolTypeAssignAnswer ReadAssignAnswer(JsonElement body) =>
        body.Deserialize(PoolTypeForwardJsonContext.Default.PoolTypeAssignAnswer)
            ?? throw new JsonException("A forwarded assignment was answered with an empty answer.");
}
