namespace Reeve.Infrastructure.Automations.Fires;

public interface IAutomationFires
{
    void Enqueue(AutomationFire fire);

    Task<AutomationFireResult> FireAsync(AutomationFire fire, CancellationToken cancellationToken);
}

public enum AutomationFireResult
{
    Started,
    Queued,
    NotStarted,
}
