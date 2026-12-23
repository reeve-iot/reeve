namespace Reeve.Infrastructure.Cameras;

public enum CameraSlotBudget
{
    LiveViewer = 0,

    EventMedia = 1,
}

public interface ICameraViewerSlotGate
{
    IDisposable? TryAcquire(Guid deviceId, int maxConcurrent, CameraSlotBudget budget = CameraSlotBudget.LiveViewer);
}
