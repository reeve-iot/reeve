using System.Text.Json.Serialization;

namespace Reeve.Egress.Serialization;

internal sealed record TlsRejectionMetadata(
    [property: JsonPropertyName("policyErrors")] string PolicyErrors,
    [property: JsonPropertyName("chainStatus")] IReadOnlyList<string> ChainStatus,
    [property: JsonPropertyName("subject")] string? Subject,
    [property: JsonPropertyName("issuer")] string Issuer,
    [property: JsonPropertyName("notBefore")] DateTimeOffset? NotBefore,
    [property: JsonPropertyName("notAfter")] DateTimeOffset? NotAfter,
    [property: JsonPropertyName("thumbprintSha256")] string? ThumbprintSha256);

[JsonSerializable(typeof(TlsRejectionMetadata))]
internal sealed partial class EgressJsonContext : JsonSerializerContext;
