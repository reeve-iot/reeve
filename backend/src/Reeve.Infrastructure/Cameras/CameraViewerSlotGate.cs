namespace Reeve.Infrastructure.Cameras;

internal sealed class CameraViewerSlotGate : ICameraViewerSlotGate
{
    private readonly Lock gate = new();
    private readonly Dictionary<(Guid DeviceId, CameraSlotBudget Budget), int> held = [];

    public IDisposable? TryAcquire(Guid deviceId, int maxConcurrent, CameraSlotBudget budget = CameraSlotBudget.LiveViewer)
    {
        var key = (deviceId, budget);
        lock (gate)
        {
            var taken = held.GetValueOrDefault(key);
            if (taken >= maxConcurrent)
            {
                return null;
            }

            held[key] = taken + 1;
        }

        return new Slot(this, key);
    }

    private void Release((Guid DeviceId, CameraSlotBudget Budget) key)
    {
        lock (gate)
        {
            if (held[key] == 1)
            {
                held.Remove(key);
            }
            else
            {
                held[key]--;
            }
        }
    }

    private sealed class Slot(CameraViewerSlotGate owner, (Guid DeviceId, CameraSlotBudget Budget) key) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                owner.Release(key);
            }
        }
    }
}
