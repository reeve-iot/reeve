using System.Diagnostics.Metrics;
using Reeve.Application.Telemetry;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

internal sealed class ObservationTestMeterFactory(string id) : IMeterFactory
{
    public const string IdTag = "observation-test-id";

    private readonly List<Meter> _meters = [];

    public ObservationTestMeterFactory()
        : this(Guid.NewGuid().ToString("N"))
    {
    }

    public Meter Create(MeterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Tags = [new KeyValuePair<string, object?>(IdTag, id)];
        var meter = new Meter(options);
        _meters.Add(meter);
        return meter;
    }

    public void Dispose()
    {
        foreach (var meter in _meters) meter.Dispose();
        _meters.Clear();
    }
}

internal readonly record struct ObservationMeasurement(string Name, double Value, IReadOnlyDictionary<string, string> Tags)
{
    public string Tag(string name) => Tags.GetValueOrDefault(name, string.Empty);
}

internal sealed class ObservationMeterProbe : IDisposable
{
    private readonly string _id = Guid.NewGuid().ToString("N");
    private readonly MeterListener _listener = new();
    private readonly Lock _lock = new();
    private readonly List<ObservationMeasurement> _seen = [];

    public ObservationMeterProbe()
    {
        Metrics = new ObservationMetrics(new ObservationTestMeterFactory(_id));
        _listener.InstrumentPublished += (instrument, listener) =>
        {
            if (Mine(instrument)) listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((i, m, t, _) => Add(i, m, t));
        _listener.SetMeasurementEventCallback<int>((i, m, t, _) => Add(i, m, t));
        _listener.SetMeasurementEventCallback<double>((i, m, t, _) => Add(i, m, t));
        _listener.Start();
    }

    public ObservationMetrics Metrics { get; }

    public Action<ObservationMeasurement>? Recorded { get; set; }

    public void Collect(bool fresh = false)
    {
        if (fresh)
        {
            lock (_lock) _seen.Clear();
        }

        _listener.RecordObservableInstruments();
    }

    public IReadOnlyList<ObservationMeasurement> Seen(string name)
    {
        lock (_lock) return [.. _seen.Where(m => m.Name == name)];
    }

    public IReadOnlyList<ObservationMeasurement> Latest(string name)
    {
        var byTags = new Dictionary<string, ObservationMeasurement>(StringComparer.Ordinal);
        foreach (var measurement in Seen(name))
            byTags[string.Join('|', measurement.Tags.OrderBy(t => t.Key).Select(t => $"{t.Key}={t.Value}"))] = measurement;
        return [.. byTags.Values];
    }

    public double Total(string name) => Seen(name).Sum(m => m.Value);

    public IReadOnlyList<string> TagValues()
    {
        lock (_lock) return [.. _seen.SelectMany(m => m.Tags.Values)];
    }

    public void Dispose()
    {
        _listener.Dispose();
        Metrics.Dispose();
    }

    private bool Mine(Instrument instrument) =>
        instrument.Meter.Name == ObservationMetrics.MeterName
        && instrument.Meter.Tags?.Any(t => (string?)t.Value == _id) == true;

    private void Add<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        where T : struct
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tag in tags) labels[tag.Key] = tag.Value?.ToString() ?? string.Empty;
        var measurement = new ObservationMeasurement(instrument.Name, Convert.ToDouble(value), labels);
        lock (_lock) _seen.Add(measurement);
        Recorded?.Invoke(measurement);
    }
}

internal static class ObservationTestTelemetry
{
    public const string Workload = "test.workload";

    public static ObservationMetrics Metrics() => new(new ObservationTestMeterFactory());
}
