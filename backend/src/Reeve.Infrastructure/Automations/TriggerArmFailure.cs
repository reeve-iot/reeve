namespace Reeve.Infrastructure.Automations;

public enum TriggerArmFailureReason
{
    TimedOut,
    Faulted,
    TypeNotRegistered
}

public sealed record TriggerArmFailure(
    TriggerArmFailureReason Reason,
    string? Message,
    DateTimeOffset FailedAtUtc);
