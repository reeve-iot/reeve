using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Application.Abstractions;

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
    Guid CallId = default)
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

internal sealed record PoolTypeAlertRequest(
    [property: JsonRequired] string SubscriberName,
    [property: JsonRequired] JsonElement Delivery);

internal sealed record PoolTypeAlertAnswer([property: JsonRequired] string Outcome);

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PoolTypeForwardRequest))]
[JsonSerializable(typeof(PoolTypeAlertRequest))]
[JsonSerializable(typeof(PoolTypeAlertAnswer))]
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
}
