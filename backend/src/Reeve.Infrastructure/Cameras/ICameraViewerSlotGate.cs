namespace Reeve.Infrastructure.Cameras;

public enum CameraSlotBudget
{
    LiveViewer = 0,

    EventMedia = 1,
}

public enum CameraSlotRenewalResult
{
    Renewed,
    Reclaimed,
    Refused,
    Unavailable,
}

public interface ICameraViewerSlotGate
{
    TimeSpan RenewInterval { get; }

    Task<bool> TryAcquireAsync(
        Guid deviceId,
        string slotToken,
        int maxConcurrent,
        CancellationToken cancellationToken,
        CameraSlotBudget budget = CameraSlotBudget.LiveViewer);

    Task<CameraSlotRenewalResult> RenewAsync(
        Guid deviceId,
        string slotToken,
        int maxConcurrent,
        CameraSlotBudget budget = CameraSlotBudget.LiveViewer);

    Task ReleaseAsync(Guid deviceId, string slotToken, CameraSlotBudget budget = CameraSlotBudget.LiveViewer);
}
