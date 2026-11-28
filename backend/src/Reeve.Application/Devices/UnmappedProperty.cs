namespace Reeve.Application.Devices;

public enum UnmappedPropertyValueType
{
    String,
    Number,
    Boolean,
    Json,
    Enum
}

public sealed record UnmappedProperty(
    string Key,
    string? DisplayName,
    UnmappedPropertyValueType ValueType,
    string? CurrentValue,
    IReadOnlyCollection<string>? AllowedValues = null,
    bool Writable = false,
    string? Unit = null,
    string? Description = null);
