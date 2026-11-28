using Reeve.Application.Devices.ModelChanges;

namespace Reeve.Application.Devices.ModelFindings;

public interface IDeviceModelAlerts
{
    Task SyncDevicesAsync(IEnumerable<Guid> deviceIds, CancellationToken cancellationToken);

    Task<int> ReconcileAsync(CancellationToken cancellationToken);

    Task AutomationsDisabledAsync(IEnumerable<DisabledAutomation> automations, string reason, Guid? workflowId, CancellationToken cancellationToken);

    Task AutomationsResumedAsync(IEnumerable<ResumedAutomation> automations, CancellationToken cancellationToken);

    Task DeviceRehomedAsync(DeviceRehomeAnnouncement rehome, CancellationToken cancellationToken);

    Task DeviceExposureChangedAsync(DeviceExposureAnnouncement exposure, CancellationToken cancellationToken);

    Task AutomationDisabledClearedAsync(Guid automationId, CancellationToken cancellationToken, DateTimeOffset? unlessSeenAfter = null);
}
