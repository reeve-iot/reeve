using Reeve.Infrastructure.Automations.Reconciling;

namespace Reeve.Infrastructure.Automations;

public interface ITriggerSyncSource
{
    Task<TriggerSyncInput?> TryReadAsync(CancellationToken cancellationToken);

    Task WaitUntilServingAsync(TimeSpan bound, CancellationToken cancellationToken);
}

public sealed record TriggerSyncInput(IReadOnlyList<TriggerSyncRow> EnabledTriggers, Func<Guid, bool> DeviceExists);
