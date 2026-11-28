using System.Diagnostics.Metrics;
using Reeve.Infrastructure.Helpers;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class TestHelperMetrics
{
    public static HelperMetrics Create() => new(new NoOpMeterFactory());

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        private readonly List<Meter> meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in meters)
                meter.Dispose();
        }
    }
}
