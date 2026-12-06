using System.Text;
using System.Text.Json;
using Reeve.Discovery.Contracts;

namespace Reeve.Infrastructure.Discovery;

public sealed class DiscoveryCandidateEnvelopeValidator
{
    private static readonly HashSet<string> KnownTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ssdp", "usb", "ble", "dhcp"
    };

    private const int MaxIdentifierLength = 256;
    private const int MaxMetadataSizeBytes = 4096;

    public static (bool IsValid, string? RejectionReason) Validate(DiscoveryCandidateEnvelope envelope)
    {
        if (!KnownTypes.Contains(envelope.Type))
        {
            return (false, "type_unknown");
        }

        if (string.IsNullOrWhiteSpace(envelope.Identifier))
        {
            return (false, "identifier_empty");
        }

        if (envelope.Identifier.Length > MaxIdentifierLength)
        {
            return (false, "identifier_too_long");
        }

        if (envelope.Metadata != null)
        {
            var metadataJson = JsonSerializer.Serialize(envelope.Metadata);
            var metadataBytes = Encoding.UTF8.GetByteCount(metadataJson);
            if (metadataBytes > MaxMetadataSizeBytes)
            {
                return (false, "payload_too_large");
            }
        }

        return (true, null);
    }
}
