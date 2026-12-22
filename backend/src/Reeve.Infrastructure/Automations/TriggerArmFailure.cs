namespace Reeve.Infrastructure.Automations;

public enum TriggerArmFailureReason
{
    Faulted,
    TypeNotRegistered
}

public sealed record TriggerArmFailure(
    TriggerArmFailureReason Reason,
    string? Message);
