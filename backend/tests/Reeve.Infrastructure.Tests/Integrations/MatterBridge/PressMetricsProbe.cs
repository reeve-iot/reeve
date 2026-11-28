using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Reeve.Application.Telemetry;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

internal sealed class PressMetricsProbe : IMeterFactory
{
    private readonly List<Meter> meters = [];
    private readonly MeterListener listener = new();
    private readonly ConcurrentQueue<string> outcomes = new();

    public DomainMetrics Metrics { get; }

    public PressMetricsProbe()
    {
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "reeve_matter_bridge_button_presses_total" && ReferenceEquals(instrument.Meter.Scope, this))
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "outcome") outcomes.Enqueue((string)tag.Value!);
        });
        listener.Start();
        Metrics = new DomainMetrics(this);
    }

    public IReadOnlyList<string> Outcomes => outcomes.ToArray();

    public int Count(string outcome) => outcomes.Count(item => item == outcome);

    public Meter Create(MeterOptions options)
    {
        var meter = new Meter(new MeterOptions(options.Name) { Version = options.Version, Tags = options.Tags, Scope = this });
        meters.Add(meter);
        return meter;
    }

    public void Dispose()
    {
        listener.Dispose();
        foreach (var meter in meters) meter.Dispose();
    }
}
