using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class AuditOptions
{
    public const string SectionName = "Audit";

    [Range(1, 3650)]
    public int RetentionDays { get; set; } = 365;

    public bool LogSensitiveData { get; set; } = true;
}

[OptionsValidator]
public sealed partial class AuditOptionsAnnotationsValidator : IValidateOptions<AuditOptions>;
