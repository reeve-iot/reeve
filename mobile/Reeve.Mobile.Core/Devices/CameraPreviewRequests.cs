namespace Reeve.Mobile.Core.Devices;

public sealed class CameraPreviewRequests
{
    private readonly object gate = new();
    private readonly HashSet<Guid> cameras = [];

    public bool Contains(Guid cameraDeviceId)
    {
        lock (gate)
        {
            return cameras.Contains(cameraDeviceId);
        }
    }

    public void Add(Guid cameraDeviceId)
    {
        lock (gate)
        {
            cameras.Add(cameraDeviceId);
        }
    }

    public void Remove(Guid cameraDeviceId)
    {
        lock (gate)
        {
            cameras.Remove(cameraDeviceId);
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            cameras.Clear();
        }
    }
}
