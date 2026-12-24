using System.Diagnostics.Metrics;
using Reeve.Application.Telemetry;

namespace Reeve.Infrastructure.Tests.Automations;

internal static class TestDomainMetrics
{
    public static DomainMetrics Create() => new(new NoOpMeterFactory());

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
