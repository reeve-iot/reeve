namespace Reeve.PluginAbstractions.Devices;

/// <summary>Optional interface for a plugin that must act when an operator removes its device sources in Reeve.
/// Delivery is best-effort, at most once, on one replica, and never for a source the plugin itself reported removed.</summary>
public interface IDeviceSourceRemovalHandler
{
    /// <summary>What removing this source also does, shown in the removal dialog; null if nothing. May run concurrently on
    /// pool threads and is abandoned after 2 s, so read local state only, never block, do not throw.</summary>
    string? DescribeSourceRemoval(string sourceId) => null;

    /// <summary>Called after the removal committed, with the sources it took and those the instance still has.
    /// Bounded by a host timeout and never retried: a failure is logged and the sources stay removed.</summary>
    Task OnSourcesRemovedAsync(DeviceSourcesRemovedNotice notice, CancellationToken cancellationToken);
}

/// <summary>The removal of one plugin instance's sources. <paramref name="RemainingSourceIds"/> is read after the commit,
/// so a plugin can tell whether the device behind a source still has another source in Reeve.</summary>
public sealed record DeviceSourcesRemovedNotice(
    IReadOnlyList<string> RemovedSourceIds,
    IReadOnlyCollection<string> RemainingSourceIds,
    Guid? ActorUserId);
