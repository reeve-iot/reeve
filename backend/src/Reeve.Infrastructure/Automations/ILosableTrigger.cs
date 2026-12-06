namespace Reeve.Infrastructure.Automations;

internal interface ILosableTrigger
{
    bool IsLost { get; }
}
