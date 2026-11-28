namespace Reeve.Domain.Entities;

public sealed class IntegrationSetting
{
    public const int MaxKeyLength = 100;

    private IntegrationSetting()
    {
    }

    public IntegrationSetting(Guid id, string integrationKey, string settingKey, string valueJson, DateTimeOffset updatedAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Integration setting id is required.", nameof(id)) : id;
        IntegrationKey = NormalizeRequired(integrationKey, nameof(integrationKey));
        SettingKey = NormalizeRequired(settingKey, nameof(settingKey));
        ValueJson = NormalizeRequired(valueJson, nameof(valueJson));
        UpdatedAtUtc = updatedAtUtc;
    }

    public Guid Id { get; private set; }

    public string IntegrationKey { get; private set; } = null!;

    public string SettingKey { get; private set; } = null!;

    public string ValueJson { get; private set; } = null!;

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void UpdateValue(string valueJson, DateTimeOffset updatedAtUtc)
    {
        ValueJson = NormalizeRequired(valueJson, nameof(valueJson));
        UpdatedAtUtc = updatedAtUtc;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}
