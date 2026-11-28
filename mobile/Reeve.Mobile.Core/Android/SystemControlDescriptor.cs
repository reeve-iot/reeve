namespace Reeve.Mobile.Core.Android;

public enum SystemControlTemplateKind
{
    None = 0,

    Toggle = 1,

    ToggleRange = 2,

    Range = 3,
}

public enum SystemControlStatus
{
    Unknown = 0,

    Ok = 1,

    Disabled = 2,

    Error = 3,
}

public sealed record SystemControlRange
{
    private SystemControlRange(string templateId, float min, float max, float current, float step, string format)
    {
        TemplateId = templateId;
        Min = min;
        Max = max;
        Current = current;
        Step = step;
        Format = format;
    }

    public string TemplateId { get; private init; }

    public float Min { get; private init; }

    public float Max { get; private init; }

    public float Current { get; private init; }

    public float Step { get; private init; }

    public string Format { get; private init; }

    public static SystemControlRange? TryCreate(
        string templateId,
        float min,
        float max,
        float current,
        float step,
        string format)
    {
        if (!float.IsFinite(min) || !float.IsFinite(max) || !float.IsFinite(current) || !float.IsFinite(step))
        {
            return null;
        }

        if (min > max || current < min || current > max || step <= 0f)
        {
            return null;
        }

        return new SystemControlRange(templateId, min, max, current, step, format);
    }
}

public sealed record SystemControlDescriptor(
    string ControlId,
    string Title,
    string Subtitle,
    string? Structure,
    string? Zone,
    string DeviceTypeToken,
    SystemControlTemplateKind TemplateKind,
    SystemControlRange? Range,
    bool IsOn,
    string? StatusText,
    bool AuthRequired,
    SystemControlStatus Status,
    IReadOnlyList<string> CriticalCapabilityKeys,
    DateTimeOffset? CapturedAtUtc);
