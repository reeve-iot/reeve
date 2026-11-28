using System.Diagnostics.Metrics;
using Reeve.Application.Telemetry;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class TestAnalyticsMetrics
{
    public static AnalyticsMetrics Create() => new(new NoOpMeterFactory());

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
