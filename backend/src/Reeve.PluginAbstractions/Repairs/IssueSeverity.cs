namespace Reeve.PluginAbstractions.Repairs;

/// <summary>Severity for a plugin-raised issue. Mirrors <c>Reeve.Domain.Entities.IssueSeverity</c>, because
/// plugin-facing code must not reference the Domain layer.</summary>
public enum IssueSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
    Critical = 3,
}
