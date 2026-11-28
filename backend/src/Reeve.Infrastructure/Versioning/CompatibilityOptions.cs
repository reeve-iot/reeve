using Reeve.Application.Versioning;

namespace Reeve.Infrastructure.Versioning;

public sealed class CompatibilityOptions
{
    public const string SectionName = "Repositories";

    public CompatibilityEnforcementMode CompatibilityEnforcement { get; set; } = CompatibilityEnforcementMode.Enforce;
}
