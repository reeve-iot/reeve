namespace Reeve.Domain.Entities;

public sealed class TelemetrySample
{
    private TelemetrySample()
    {
    }

    public const int MaxMetricNameLength = 100;

    public const int MaxTextValueLength = 500;

    public TelemetrySample(Guid id, Guid logicalDeviceId, DateTimeOffset recordedAtUtc, string metricName, double? numericValue, string? textValue, bool? boolValue, string? unit, string? quality)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Telemetry id is required.", nameof(id)) : id;
        LogicalDeviceId = logicalDeviceId == Guid.Empty ? throw new ArgumentException("Logical device id is required.", nameof(logicalDeviceId)) : logicalDeviceId;
        RecordedAtUtc = recordedAtUtc;
        MetricName = NormalizeRequired(metricName, nameof(metricName));
        NumericValue = numericValue;
        TextValue = Truncate(NormalizeOptional(textValue));
        BoolValue = boolValue;
        Unit = NormalizeOptional(unit);
        Quality = NormalizeOptional(quality);
    }

    private static string? Truncate(string? value) =>
        value is { Length: > MaxTextValueLength } ? value[..MaxTextValueLength] : value;

    public Guid Id { get; private set; }

    public Guid LogicalDeviceId { get; private set; }

    public DateTimeOffset RecordedAtUtc { get; private set; }

    public string MetricName { get; private set; } = null!;

    public double? NumericValue { get; private set; }

    public string? TextValue { get; private set; }

    public bool? BoolValue { get; private set; }

    public string? Unit { get; private set; }

    public string? Quality { get; private set; }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

public sealed class DeviceStateEvent
{
    public const int MaxStatePropertyLength = 100;

    public const int MaxValueLength = 500;

    private DeviceStateEvent()
    {
    }

    public DeviceStateEvent(Guid id, Guid logicalDeviceId, DateTimeOffset occurredAtUtc, string stateProperty, string? previousValue, string? newValue, string eventSource)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("State event id is required.", nameof(id)) : id;
        LogicalDeviceId = logicalDeviceId == Guid.Empty ? throw new ArgumentException("Logical device id is required.", nameof(logicalDeviceId)) : logicalDeviceId;
        OccurredAtUtc = occurredAtUtc;
        StateProperty = NormalizeRequired(stateProperty, nameof(stateProperty));
        PreviousValue = NormalizeOptional(previousValue);
        NewValue = NormalizeOptional(newValue);
        EventSource = NormalizeRequired(eventSource, nameof(eventSource));
    }

    public Guid Id { get; private set; }

    public Guid LogicalDeviceId { get; private set; }

    public DateTimeOffset OccurredAtUtc { get; private set; }

    public string StateProperty { get; private set; } = null!;

    public string? PreviousValue { get; private set; }

    public string? NewValue { get; private set; }

    public string EventSource { get; private set; } = null!;

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

public sealed class DeviceEventLog
{
    public const int MaxPlateLength = 64;

    private DeviceEventLog()
    {
    }

    public DeviceEventLog(
        Guid id,
        Guid logicalDeviceId,
        DateTimeOffset occurredAtUtc,
        string eventType,
        int? buttonIndex,
        int? clickCount,
        string? sceneId,
        string? rawJson,
        string? objectClass = null,
        string? zone = null,
        double? confidence = null,
        string? chimeSound = null,
        string? eventId = null,
        string? plate = null,
        double? plateScore = null,
        string? soundClass = null)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Device event id is required.", nameof(id)) : id;
        LogicalDeviceId = logicalDeviceId == Guid.Empty ? throw new ArgumentException("Logical device id is required.", nameof(logicalDeviceId)) : logicalDeviceId;
        OccurredAtUtc = occurredAtUtc;
        EventType = NormalizeRequired(eventType, nameof(eventType));
        ButtonIndex = buttonIndex;
        ClickCount = clickCount;
        SceneId = NormalizeOptional(sceneId);
        RawJson = NormalizeOptional(rawJson);
        ObjectClass = NormalizeOptional(objectClass);
        Zone = NormalizeOptional(zone);
        Confidence = confidence;
        ChimeSound = NormalizeOptional(chimeSound);
        EventId = NormalizeOptional(eventId);
        Plate = NormalizeOptional(plate);
        PlateScore = plateScore;
        SoundClass = NormalizeOptional(soundClass);
    }

    public Guid Id { get; private set; }

    public Guid LogicalDeviceId { get; private set; }

    public DateTimeOffset OccurredAtUtc { get; private set; }

    public string EventType { get; private set; } = null!;

    public int? ButtonIndex { get; private set; }

    public int? ClickCount { get; private set; }

    public string? SceneId { get; private set; }

    public string? RawJson { get; private set; }

    public string? ObjectClass { get; private set; }

    public string? Zone { get; private set; }

    public double? Confidence { get; private set; }

    public string? ChimeSound { get; private set; }

    public string? EventId { get; private set; }

    public string? Plate { get; private set; }

    public double? PlateScore { get; private set; }

    public string? SoundClass { get; private set; }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

public sealed class IntegrationEventLog
{
    private IntegrationEventLog()
    {
    }

    public IntegrationEventLog(Guid id, IntegrationKind integrationKind, DateTimeOffset occurredAtUtc, string severity, string eventCode, string? payloadSummary)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Integration event id is required.", nameof(id)) : id;
        IntegrationKind = integrationKind;
        OccurredAtUtc = occurredAtUtc;
        Severity = NormalizeRequired(severity, nameof(severity));
        EventCode = NormalizeRequired(eventCode, nameof(eventCode));
        PayloadSummary = NormalizeOptional(payloadSummary);
    }

    public IntegrationEventLog(Guid id, Guid pluginInstanceId, DateTimeOffset occurredAtUtc, string severity, string eventCode, string? payloadSummary)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Integration event id is required.", nameof(id)) : id;
        PluginInstanceId = pluginInstanceId == Guid.Empty ? throw new ArgumentException("Plugin instance id is required.", nameof(pluginInstanceId)) : pluginInstanceId;
        OccurredAtUtc = occurredAtUtc;
        Severity = NormalizeRequired(severity, nameof(severity));
        EventCode = NormalizeRequired(eventCode, nameof(eventCode));
        PayloadSummary = NormalizeOptional(payloadSummary);
    }

    public Guid Id { get; private set; }

    public IntegrationKind? IntegrationKind { get; private set; }

    public Guid? PluginInstanceId { get; private set; }

    public DateTimeOffset OccurredAtUtc { get; private set; }

    public string Severity { get; private set; } = null!;

    public string EventCode { get; private set; } = null!;

    public string? PayloadSummary { get; private set; }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
