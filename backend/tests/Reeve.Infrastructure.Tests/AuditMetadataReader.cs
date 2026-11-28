using System.Text.Json;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests;

internal static class AuditMetadataReader
{
    public static string? Reason(AuditEntry entry) => Field(entry, "reason");

    public static string? Field(AuditEntry entry, string name)
    {
        if (entry.Metadata is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(entry.Metadata));
        return document.RootElement.TryGetProperty(name, out var value) ? value.ToString() : null;
    }
}
