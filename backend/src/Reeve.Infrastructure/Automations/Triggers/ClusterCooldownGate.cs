using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed class ClusterCooldownGate(WindowClaim windows) : ICooldownGate
{
    public const string Use = "cooldown";

    public Task<bool> TryClaimAsync(string key, TimeSpan window, CancellationToken cancellationToken) =>
        windows.TryClaimAsync(
            Use, key, window, CooldownKey.TriggerScope(key), cancellationToken);
}
