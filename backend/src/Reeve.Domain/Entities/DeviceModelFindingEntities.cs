namespace Reeve.Domain.Entities;

public enum FindingSeverity
{
    Warning,
    Error,
}

public sealed class DeviceModelFinding
{
    private DeviceModelFinding() { }

    public DeviceModelFinding(Guid id, Guid deviceId, string objectType, Guid objectId, string reference,
        string code, string message, FindingSeverity severity, Guid? modelEventId, DateTimeOffset createdAtUtc, string? channelLabel = null)
    {
        Id = id;
        DeviceId = deviceId;
        ObjectType = objectType;
        ObjectId = objectId;
        Reference = reference;
        Code = code;
        Message = message;
        Severity = severity;
        ModelEventId = modelEventId;
        CreatedAtUtc = createdAtUtc;
        ChannelLabel = channelLabel;
    }

    public Guid Id { get; private set; }
    public Guid DeviceId { get; private set; }
    public string ObjectType { get; private set; } = null!;
    public Guid ObjectId { get; private set; }
    public string Reference { get; private set; } = null!;
    public string Code { get; private set; } = null!;
    public string Message { get; private set; } = null!;
    public FindingSeverity Severity { get; private set; }
    public Guid? ModelEventId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset? ClearedAtUtc { get; private set; }

    public string? ChannelLabel { get; private set; }

    public void Clear(DateTimeOffset now) => ClearedAtUtc = now;

    public void Reraise(FindingSeverity severity, string message, Guid? eventId, string? channelLabel = null)
    {
        Severity = severity;
        Message = message;
        ModelEventId = eventId ?? ModelEventId;
        ChannelLabel = channelLabel ?? ChannelLabel;
        ClearedAtUtc = null;
    }
}
