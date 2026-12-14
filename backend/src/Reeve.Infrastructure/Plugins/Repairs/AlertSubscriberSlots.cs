using Reeve.PluginAbstractions.Alerts;

namespace Reeve.Infrastructure.Plugins.Repairs;

internal enum AlertSubscriberReplacementResult
{
    Replaced,
    Failed,
    Superseded,
}

internal enum AlertEnqueueResult
{
    Queued,
    Full,
    NoSlot,
}

internal sealed record AlertSubscriberReplacement(AlertSubscriberReplacementResult Result, string? Reason = null)
{
    public Task Retired { get; init; } = Task.CompletedTask;
}

public sealed record AlertSubscriberWithdrawal(int Withdrawn, Task Retired);

public interface IAlertSubscriberWithdrawal
{
    Task<AlertSubscriberWithdrawal> WithdrawOwnedAsync(string pluginTypeId);
}

internal interface IAlertSubscriberSlots : IAlertSubscriberWithdrawal
{
    bool HoldsSlotsOf(string pluginTypeId);

    AlertEnqueueResult TryEnqueue(string pluginTypeId, string subscriberName, RepairsIssueRaisedEvent alert);

    Task<AlertSubscriberReplacement> ReplaceOwnedAsync(
        string pluginTypeId, IReadOnlyList<PluginAlertSubscriberType> types, RegistryCommit commit,
        CancellationToken cancellationToken);
}
