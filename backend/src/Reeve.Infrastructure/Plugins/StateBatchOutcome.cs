namespace Reeve.Infrastructure.Plugins;

internal sealed class StateBatchOutcome
{
    private readonly HashSet<string> unanswered = new(StringComparer.Ordinal);

    public bool HistoryHandedOver { get; set; }

    public Exception? Failure { get; private set; }

    public void LeaveUnanswered(IEnumerable<string> deviceSourceIds, Exception failure)
    {
        unanswered.UnionWith(deviceSourceIds);
        Failure ??= failure;
    }

    public bool IsUnanswered(string deviceSourceId) => unanswered.Contains(deviceSourceId);
}
