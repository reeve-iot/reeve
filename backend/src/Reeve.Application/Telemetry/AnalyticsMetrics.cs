using System.Diagnostics.Metrics;

namespace Reeve.Application.Telemetry;

public sealed class AnalyticsMetrics : IDisposable
{
    public const string MeterName = "Reeve.Analytics";

    public const string RoutingCounterName = "reeve.analytics.routing";

    private readonly Meter meter;
    private readonly Counter<long> routingDecisions;

    public AnalyticsMetrics(IMeterFactory meterFactory)
    {
        meter = meterFactory.Create(MeterName);

        routingDecisions = meter.CreateCounter<long>(
            RoutingCounterName,
            description: "Analytics routing decisions emitted by AnalyticsService. Labels: source (raw|hourly).");
    }

    public void RecordRoutingDecision(string source)
    {
        routingDecisions.Add(1, new KeyValuePair<string, object?>("source", source));
    }

    public static class RoutingSourceLabel
    {
        public const string Raw = "raw";
        public const string Hourly = "hourly";
    }

    public void Dispose() => meter.Dispose();
}
