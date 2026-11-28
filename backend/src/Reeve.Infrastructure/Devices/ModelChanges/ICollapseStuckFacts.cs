using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed record CollapseStuckFacts(Guid PluginInstanceId, string PluginSourceId, string DeviceName, IReadOnlyList<string> ReplacedNames);

public interface ICollapseStuckFacts
{
    Task<CollapseStuckFacts?> ReadAsync(Guid sourceId, IReadOnlyCollection<string> replacedSourceIds, CancellationToken cancellationToken);

    Task<IReadOnlySet<Guid>> ReadLiveJobIdsAsync(IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken);

    Task<IReadOnlyList<DeviceModelJob>> ReadStuckJobsAsync(int threshold, DateTimeOffset now, CancellationToken cancellationToken);
}
