namespace Reeve.Infrastructure.Automations.Fires;

public sealed record AutomationFire(
    Guid AutomationId,
    Guid TriggerId,
    string TriggerTypeId,
    string ConfigurationJson,
    DateTimeOffset OccurredAtUtc,
    IReadOnlyDictionary<string, object?>? Payload,
    Guid? FiringDeviceId,
    FireInterval? Interval);

public sealed record FireInterval(string Subject, TimeSpan Length);
