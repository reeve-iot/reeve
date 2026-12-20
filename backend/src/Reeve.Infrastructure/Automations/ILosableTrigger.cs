namespace Reeve.Infrastructure.Automations;

internal interface ILosableTrigger
{
    Task<bool> IsLostAsync(CancellationToken cancellationToken);
}
