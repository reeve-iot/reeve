namespace Reeve.PluginAbstractions.Alerts;

/// <summary>Wire-format payload for the <c>RepairsIssueRaised</c> event, published via <see cref="ISystemAlertBus"/>.
/// <see cref="Severity"/> is one of Info/Warning/Error/Critical as a string.</summary>
public sealed record RepairsIssueRaisedEvent(
    Guid IssueId,
    Guid PluginInstanceId,
    string Code,
    string Severity,
    string Message,
    string? FixHint,
    string? RepairFlowId,
    DateTimeOffset RaisedAtUtc);
