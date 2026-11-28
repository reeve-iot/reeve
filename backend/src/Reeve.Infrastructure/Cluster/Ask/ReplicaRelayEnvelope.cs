using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;

namespace Reeve.Infrastructure.Cluster.Ask;

public sealed record ReplicaRelayRequest(
    [property: JsonPropertyName("id"), JsonRequired] Guid Id,
    [property: JsonPropertyName("type"), JsonRequired] string Type,
    [property: JsonPropertyName("expectedProcess")] Guid? ExpectedProcess,
    [property: JsonPropertyName("body"), JsonRequired] string Body);

[JsonConverter(typeof(JsonStringEnumConverter<ReplicaRelayStatus>))]
public enum ReplicaRelayStatus
{
    [JsonStringEnumMemberName("ok")] Ok,
    [JsonStringEnumMemberName("gone")] Gone,
    [JsonStringEnumMemberName("busy")] Busy,
    [JsonStringEnumMemberName("failed")] Failed,
}

public sealed record ReplicaRelayAnswer(
    [property: JsonPropertyName("id"), JsonRequired] Guid Id,
    [property: JsonPropertyName("status"), JsonRequired] ReplicaRelayStatus Status,
    [property: JsonPropertyName("body")] string? Body);

public sealed class ReplicaRelayEnvelope(IDataProtectionProvider dataProtectionProvider)
{
    internal const string ProtectorPurpose = "Reeve.ReplicaRequestRelay";

    private const byte Format = 1;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { RespectNullableAnnotations = true };

    private readonly IDataProtector requests = dataProtectionProvider.CreateProtector(ProtectorPurpose, "request");
    private readonly IDataProtector answers = dataProtectionProvider.CreateProtector(ProtectorPurpose, "answer");

    public ReadOnlyMemory<byte> SealRequest(ReplicaRelayRequest request) => Seal(requests, request);

    public ReadOnlyMemory<byte> SealAnswer(ReplicaRelayAnswer answer) => Seal(answers, answer);

    public ReplicaRelayRequest? OpenRequest(ReadOnlyMemory<byte> bytes) => Open<ReplicaRelayRequest>(requests, bytes);

    public ReplicaRelayAnswer? OpenAnswer(ReadOnlyMemory<byte> bytes, Guid requestId) =>
        Open<ReplicaRelayAnswer>(answers, bytes) is { } answer && answer.Id == requestId ? answer : null;

    private static ReadOnlyMemory<byte> Seal<T>(IDataProtector protector, T value)
    {
        var sealedJson = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions));
        var bytes = new byte[sealedJson.Length + 1];
        bytes[0] = Format;
        sealedJson.CopyTo(bytes, 1);
        return bytes;
    }

    private static T? Open<T>(IDataProtector protector, ReadOnlyMemory<byte> bytes)
        where T : class
    {
        if (bytes.Length < 2 || bytes.Span[0] != Format)
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(protector.Unprotect(bytes.Span[1..].ToArray()), JsonOptions);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException)
        {
            return null;
        }
    }
}
