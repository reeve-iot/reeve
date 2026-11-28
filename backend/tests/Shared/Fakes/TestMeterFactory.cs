using System.Diagnostics.Metrics;

namespace Reeve.Tests.Shared.Fakes;

public sealed class TestMeterFactory : IMeterFactory
{
    private readonly List<Meter> meters = [];

    public IReadOnlyList<Meter> Created
    {
        get
        {
            lock (meters)
                return [.. meters];
        }
    }

    public Meter Create(MeterOptions options)
    {
        var meter = new Meter(options.Name, options.Version);
        lock (meters)
            meters.Add(meter);
        return meter;
    }

    public void Dispose()
    {
        lock (meters)
        {
            foreach (var meter in meters)
                meter.Dispose();
        }
    }
}
