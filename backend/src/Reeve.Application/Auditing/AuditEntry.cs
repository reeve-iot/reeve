namespace Reeve.Application.Auditing;

public sealed record AuditEntry(
    Guid? ActorUserId,
    string Action,
    string EntityType,
    Guid? EntityId = null,
    object? Metadata = null);
