namespace Reeve.Contracts.Devices;

/// <param name="ObjectName">The owner's current name, for the entry's link; null when the owner no longer exists.</param>
public sealed record DeviceModelFindingDto(Guid Id, Guid DeviceId, string ObjectType, Guid ObjectId,
    string Reference, string Code, string Message, string Severity, Guid? ModelEventId,
    DateTimeOffset CreatedAtUtc, DateTimeOffset? ClearedAtUtc, string? ObjectName = null);
