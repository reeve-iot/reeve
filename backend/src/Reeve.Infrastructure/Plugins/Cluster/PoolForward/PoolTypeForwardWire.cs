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
    long DeadlineMilliseconds)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("PoolId = ").Append(PoolId)
            .Append(", PluginTypeId = ").Append(PluginTypeId)
            .Append(", Operation = ").Append(Operation)
            .Append(", Body = ***");
        return true;
    }
}

internal sealed record PoolTypeAssignRequest(
    [property: JsonRequired] Guid ActorUserId,
    [property: JsonRequired, JsonConverter(typeof(CallerNameConverter))] CapabilityCaller Caller);

internal sealed class CallerNameConverter() : JsonStringEnumConverter<CapabilityCaller>(allowIntegerValues: false);

internal sealed record PoolTypeAssignAnswer;

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PoolTypeForwardRequest))]
[JsonSerializable(typeof(PoolTypeAssignRequest))]
[JsonSerializable(typeof(PoolTypeAssignAnswer))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class PoolTypeForwardJsonContext : JsonSerializerContext;

internal static class PoolTypeForwardOperations
{
    public const string PoolAssign = "pool.assign";
}

internal static class PoolTypeForwardCodes
{
    public const string RequestTooLarge = "forward_request_too_large";

    public const string ResponseTooLarge = "forward_response_too_large";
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
            || string.IsNullOrEmpty(request.Operation) || request.DeadlineMilliseconds <= 0
            ? throw new JsonException("A pool type forward does not name its pool, plugin type, operation and deadline.")
            : request;
    }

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
