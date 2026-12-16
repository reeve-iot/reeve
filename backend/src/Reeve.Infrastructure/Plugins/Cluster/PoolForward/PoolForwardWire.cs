using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed record PoolForwardRequest(
    [property: JsonRequired] string Build,
    [property: JsonRequired] string PoolId,
    Guid PoolReplicaId,
    Guid InstanceId,
    long Incarnation,
    [property: JsonRequired] string Target,
    [property: JsonRequired] JsonElement Body,
    long DeadlineMilliseconds);

internal sealed record PoolForwardAnswer(
    [property: JsonRequired] string Status,
    JsonElement? Body,
    string? Code,
    string? Message,
    IReadOnlyDictionary<string, string>? Data);

internal sealed record RemoteWebRtcOpenRequest(
    [property: JsonRequired] ReplicaProcess Forwarder,
    [property: JsonRequired] string SourceId,
    Guid SessionId);

internal sealed record InstanceReloadRequest(Guid ActorUserId);

internal sealed record ReloadPreviewBuildAnswer(string? LoadedSha, string? PendingSha);

internal sealed record OAuthRefreshContextAnswer(OAuthRefreshContext? Context)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Context = ").Append(Context is null ? "null" : "***");
        return true;
    }
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PoolForwardRequest))]
[JsonSerializable(typeof(PoolForwardAnswer))]
[JsonSerializable(typeof(RemoteWebRtcOpenRequest))]
[JsonSerializable(typeof(OAuthRefreshContextAnswer))]
[JsonSerializable(typeof(InstanceReloadRequest))]
[JsonSerializable(typeof(ReloadPreviewBuildAnswer))]
[JsonSerializable(typeof(PluginReloadResponse))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class PoolForwardJsonContext : JsonSerializerContext;

internal static class PoolForwardWire
{
    public const string Kind = "plugin.pool-forward";

    public const string Ok = "ok";

    public const string Failed = "failed";

    public const string Refused = "refused";

    public const string Unreadable = "unreadable";

    public static string WriteRequest(PoolForwardRequest request) =>
        Write(request, PoolForwardJsonContext.Default.PoolForwardRequest);

    public static PoolForwardRequest ReadRequest(string payload)
    {
        var request = JsonSerializer.Deserialize(payload, PoolForwardJsonContext.Default.PoolForwardRequest)
            ?? throw new JsonException("A pool forward carried no request.");
        return string.IsNullOrEmpty(request.Build) || string.IsNullOrEmpty(request.PoolId) || string.IsNullOrEmpty(request.Target)
            || request.InstanceId == Guid.Empty || request.PoolReplicaId == Guid.Empty || request.DeadlineMilliseconds <= 0
            ? throw new JsonException("A pool forward does not name its pool, instance, target and deadline.")
            : request;
    }

    public static string WriteAnswer(PoolForwardAnswer answer) =>
        Write(answer, PoolForwardJsonContext.Default.PoolForwardAnswer);

    internal static string Write<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            JsonSerializer.Serialize(writer, value, typeInfo);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static PoolForwardAnswer ReadAnswer(string reply) =>
        JsonSerializer.Deserialize(reply, PoolForwardJsonContext.Default.PoolForwardAnswer)
            ?? throw new JsonException("A pool forward answer was empty.");

    public static string Of(string status) => WriteAnswer(new PoolForwardAnswer(status, null, null, null, null));
}

public static class PoolForwardCodes
{
    private static readonly HashSet<string> NothingRan = new(StringComparer.Ordinal)
    {
        Gone, NotHost, HostFenced, NotAdmitted, BuildMismatch, NotTaken, TooLarge, NoHost,
    };

    public const string NoHost = Reeve.Application.Plugins.PluginInstanceNotPoolHostException.ErrorCode;

    public const string Gone = "gone";

    public const string NotHost = "not-host";

    public const string HostFenced = "host_fenced";

    public const string NotAdmitted = "not-admitted";

    public const string BuildMismatch = "build_mismatch";

    public const string NotTaken = "forward_not_taken";

    public const string Failed = "forward_failed";

    public const string TooLarge = "forward_too_large";

    public const string Refused = "forward_refused";

    public static bool RanNothing(string code) => NothingRan.Contains(code);
}
