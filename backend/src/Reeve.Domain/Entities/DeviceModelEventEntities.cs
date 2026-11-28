namespace Reeve.Domain.Entities;

public sealed class DeviceModelEvent
{
    private DeviceModelEvent() { }

    public Guid Id { get; private set; }
    public Guid DeviceId { get; private set; }
    public Guid SourceId { get; private set; }
    public string Origin { get; private set; } = null!;
    public string Classification { get; private set; } = null!;
    public string? OldDescriptor { get; private set; }
    public string? NewDescriptor { get; private set; }
    public string Deltas { get; private set; } = "[]";
    public string Rewrites { get; private set; } = "[]";
    public string? Exposure { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DeviceModelEvent(Guid id, Guid deviceId, Guid sourceId, string origin, string classification,
        string? oldDescriptor, string? newDescriptor, string deltas, DateTimeOffset createdAtUtc, string rewrites = "[]", string? exposure = null)
    {
        Id = id;
        DeviceId = deviceId;
        SourceId = sourceId;
        Origin = origin;
        Classification = classification;
        OldDescriptor = oldDescriptor;
        NewDescriptor = newDescriptor;
        Deltas = deltas;
        Rewrites = rewrites;
        Exposure = exposure;
        CreatedAtUtc = createdAtUtc;
    }
}

public static class DeviceModelJobKinds
{
    public const string Revalidate = "revalidate";
    public const string Redescribe = "redescribe";
    public const string Collapse = "collapse";
    public const string Settle = "settle";
}

public static class DeviceModelJobStates
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Done = "done";
    public const string Applied = "applied";
    public const string Unchanged = "unchanged";
    public const string Failed = "failed";
}

public sealed class DeviceModelJob
{
    private DeviceModelJob() { }

    public Guid Id { get; private set; }
    public string Kind { get; private set; } = null!;
    public Guid? SourceId { get; private set; }
    public Guid DeviceId { get; private set; }
    public string Options { get; private set; } = "{}";
    public Guid? RequesterId { get; private set; }
    public string State { get; private set; } = DeviceModelJobStates.Queued;
    public string? ResultReason { get; private set; }
    public int Attempts { get; private set; }
    public string? ClaimedBy { get; private set; }
    public DateTimeOffset? LeaseUntilUtc { get; private set; }
    public DateTimeOffset? DeadlineUtc { get; private set; }
    public Guid? ModelEventId { get; private set; }
    public string[]? ChangedKeys { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }
    public DateTimeOffset? NextAttemptAtUtc { get; private set; }

    public static DeviceModelJob NewSettle(Guid id, Guid deviceId, DateTimeOffset createdAtUtc)
        => new(id, DeviceModelJobKinds.Settle, null, deviceId, "{}", null, null, null, createdAtUtc);

    public DeviceModelJob(Guid id, string kind, Guid? sourceId, Guid deviceId, string options,
        Guid? requesterId, Guid? modelEventId, string[]? changedKeys, DateTimeOffset createdAtUtc,
        DateTimeOffset? deadlineUtc = null)
    {
        Id = id;
        Kind = kind;
        SourceId = sourceId;
        DeviceId = deviceId;
        Options = options;
        RequesterId = requesterId;
        ModelEventId = modelEventId;
        ChangedKeys = changedKeys;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
        DeadlineUtc = deadlineUtc;
    }
}
