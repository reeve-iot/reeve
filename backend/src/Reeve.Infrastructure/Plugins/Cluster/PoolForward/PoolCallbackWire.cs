using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed record PoolCallbackRequest(
    [property: JsonRequired] string Build,
    Guid ProcessId,
    Guid SessionId,
    long Sequence,
    [property: JsonRequired] JsonElement Body);

internal sealed record PoolCallbackAnswer(
    [property: JsonRequired] string Status,
    string? Body)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Status = ").Append(Status).Append(", Body = ").Append(Body is null ? "null" : "***");
        return true;
    }
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PoolCallbackRequest))]
[JsonSerializable(typeof(PoolCallbackAnswer))]
internal sealed partial class PoolCallbackJsonContext : JsonSerializerContext;

internal static class PoolCallbackStatus
{
    public const string Ok = "ok";

    public const string BuildMismatch = "build_mismatch";

    public const string Fenced = "fenced";

    public const string UnknownSession = "unknown-session";

    public const string OutOfOrder = "out-of-order";

    public const string Late = "late";

    public const string Failed = "failed";

    public const string Unreadable = "unreadable";
}

internal static class PoolCallbackBudget
{
    public static readonly TimeSpan CallbackAnswerBudget = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan RevealCallbackBudget = TimeSpan.FromSeconds(20);

    public static TimeSpan DeliveryBound(TimeSpan sendOverhead) => CallbackAnswerBudget - sendOverhead;

    public static TimeSpan RevealAnswer(TimeSpan sendOverhead) => RevealCallbackBudget + sendOverhead;

    public static TimeSpan Take => PoolForwardBudget.Take(CallbackAnswerBudget);
}

internal static class PoolCallbackWire
{
    public const string Kind = "plugin.pool-callback";

    public static string WriteRequest(PoolCallbackRequest request) =>
        PoolForwardWire.Write(request, PoolCallbackJsonContext.Default.PoolCallbackRequest);

    public static PoolCallbackRequest ReadRequest(string payload)
    {
        var request = JsonSerializer.Deserialize(payload, PoolCallbackJsonContext.Default.PoolCallbackRequest)
            ?? throw new JsonException("A pool callback carried no request.");
        return string.IsNullOrEmpty(request.Build) || request.ProcessId == Guid.Empty || request.SessionId == Guid.Empty || request.Sequence < 1
            ? throw new JsonException("A pool callback does not name its build, process, session and sequence.")
            : request;
    }

    public static string WriteAnswer(PoolCallbackAnswer answer) =>
        PoolForwardWire.Write(answer, PoolCallbackJsonContext.Default.PoolCallbackAnswer);

    public static PoolCallbackAnswer ReadAnswer(string reply) =>
        JsonSerializer.Deserialize(reply, PoolCallbackJsonContext.Default.PoolCallbackAnswer)
            ?? throw new JsonException("A pool callback answer was empty.");

    public static string Of(string status) => WriteAnswer(new PoolCallbackAnswer(status, null));
}
