using Reeve.PluginAbstractions.Alerts;

using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Repairs;

internal sealed record PluginAlertSubscriberType(
    Type Type,
    string OwnerPluginTypeId,
    PluginManifestPermissions RequestedFallback)
{
    private readonly string? name;

    public string Name
    {
        get => name ?? Type.FullName ?? Type.Name;
        init => name = value;
    }

    internal PooledPartsOwner? Pooled { get; init; }
}

internal sealed record AlertSubscriberReplacement(string? Failure = null)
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

    Task<AlertSubscriberReplacement> ReplaceOwnedAsync(
        string pluginTypeId, IReadOnlyList<PluginAlertSubscriberType> types, CancellationToken cancellationToken);
}
