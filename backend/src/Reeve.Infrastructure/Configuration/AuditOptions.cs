using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class AuditOptions
{
    public const string SectionName = "Audit";

    [Range(1, 3650)]
    public int RetentionDays { get; init; } = 365;
}
