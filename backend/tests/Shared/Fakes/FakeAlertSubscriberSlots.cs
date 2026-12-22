using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Repairs;

namespace Reeve.Tests.Shared.Fakes;

internal sealed class FakeAlertSubscriberSlots : IAlertSubscriberSlots
{
    public AlertSubscriberReplacement Answer { get; set; } = new();

    public HashSet<string> Holding { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(string PluginTypeId, IReadOnlyList<PluginAlertSubscriberType> Types)> Replacements { get; } = [];

    public bool HoldsSlotsOf(string pluginTypeId) => Holding.Contains(pluginTypeId);

    public Task<AlertSubscriberReplacement> ReplaceOwnedAsync(
        string pluginTypeId, IReadOnlyList<PluginAlertSubscriberType> types, CancellationToken cancellationToken)
    {
        Replacements.Add((pluginTypeId, types));
        if (Answer.Failure is null)
            Holding.Add(pluginTypeId);
        return Task.FromResult(Answer);
    }

    public Task<AlertSubscriberWithdrawal> WithdrawOwnedAsync(string pluginTypeId) =>
        Task.FromResult(new AlertSubscriberWithdrawal(Holding.Remove(pluginTypeId) ? 1 : 0, Task.CompletedTask));
}
