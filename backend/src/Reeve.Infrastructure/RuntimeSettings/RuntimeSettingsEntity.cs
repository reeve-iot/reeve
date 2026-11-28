namespace Reeve.Infrastructure.RuntimeSettings;

internal sealed class RuntimeSettingsEntity
{
    public string Category { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;

    public bool Sensitive { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }

    public string? UpdatedBy { get; set; }
}
