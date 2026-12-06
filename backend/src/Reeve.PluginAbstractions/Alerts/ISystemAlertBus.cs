namespace Reeve.PluginAbstractions.Alerts;

/// <summary>Event bus of the backend for system-level repair/alert events, called by the host whenever a repair
/// issue is raised or materially refreshed.</summary>
public interface ISystemAlertBus
{
    /// <summary>Publishes to all registered subscribers. Subscriber failures are caught, logged and do not
    /// propagate.</summary>
    Task PublishAsync(RepairsIssueRaisedEvent alert, CancellationToken ct = default);
}

/// <summary>Observer interface for system-level repair/alert events. Implementations are discovered via DI or
/// found in a plugin's assembly by the pool that loads it, and the host delivers each event to them.</summary>
public interface ISystemAlertSubscriber
{
    /// <summary>Called after a repair issue is raised or materially refreshed.</summary>
    Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct);
}
