using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Repairs;

namespace Reeve.Tests.Shared.Fakes;

internal sealed class FakeAlertSubscriberSlots : IAlertSubscriberSlots
{
    public AlertSubscriberReplacement Answer { get; set; } = new(AlertSubscriberReplacementResult.Replaced);

    public HashSet<string> Holding { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(string PluginTypeId, IReadOnlyList<PluginAlertSubscriberType> Types)> Replacements { get; } = [];

    public bool HoldsSlotsOf(string pluginTypeId) => Holding.Contains(pluginTypeId);

    public AlertEnqueueResult Enqueued { get; set; } = AlertEnqueueResult.Queued;

    public List<(string PluginTypeId, string SubscriberName, Reeve.PluginAbstractions.Alerts.RepairsIssueRaisedEvent Alert)> Queued { get; } = [];

    public AlertEnqueueResult TryEnqueue(string pluginTypeId, string subscriberName, Reeve.PluginAbstractions.Alerts.RepairsIssueRaisedEvent alert)
    {
        Queued.Add((pluginTypeId, subscriberName, alert));
        return Enqueued;
    }

    public Task<AlertSubscriberReplacement> ReplaceOwnedAsync(
        string pluginTypeId, IReadOnlyList<PluginAlertSubscriberType> types, RegistryCommit commit,
        CancellationToken cancellationToken)
    {
        Replacements.Add((pluginTypeId, types));
        if (Answer.Result == AlertSubscriberReplacementResult.Replaced && !commit(static () => { }))
            return Task.FromResult(new AlertSubscriberReplacement(AlertSubscriberReplacementResult.Superseded));
        if (Answer.Result == AlertSubscriberReplacementResult.Replaced)
            Holding.Add(pluginTypeId);
        return Task.FromResult(Answer);
    }

    public Task<AlertSubscriberWithdrawal> WithdrawOwnedAsync(string pluginTypeId) =>
        Task.FromResult(new AlertSubscriberWithdrawal(Holding.Remove(pluginTypeId) ? 1 : 0, Task.CompletedTask));
}
