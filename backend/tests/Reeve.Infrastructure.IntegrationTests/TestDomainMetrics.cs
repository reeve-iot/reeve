using System.Diagnostics.Metrics;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class TestDomainMetrics
{
    public static DomainMetrics Create() => new(new NoOpMeterFactory());

    public static (DomainMetrics Metrics, SuspensionProbe Probe) CreateProbed()
    {
        var factory = new NoOpMeterFactory();
        var metrics = new DomainMetrics(factory);
        return (metrics, new SuspensionProbe(factory.Meters, metrics));
    }

    internal sealed class SuspensionProbe : IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly List<(string Kind, int Count)> observed = [];

        private readonly DomainMetrics owned;

        public SuspensionProbe(IReadOnlyList<Meter> meters, DomainMetrics owned)
        {
            this.owned = owned;
            listener.InstrumentPublished = (instrument, self) =>
            {
                if (meters.Contains(instrument.Meter) && instrument.Name == "reeve_workflow_active_suspensions")
                    self.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) =>
            {
                if (instrument.Name != "reeve_workflow_active_suspensions") return;
                lock (observed) observed.Add((Tag(tags, "kind"), value));
            });
            listener.Start();
        }

        public IReadOnlyDictionary<string, int> ScrapeActive()
        {
            lock (observed) observed.Clear();
            listener.RecordObservableInstruments();
            lock (observed) return observed.ToDictionary(entry => entry.Kind, entry => entry.Count);
        }

        public void Dispose()
        {
            listener.Dispose();
            owned.Dispose();
        }

        private static string Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
        {
            foreach (var tag in tags)
                if (tag.Key == name) return tag.Value?.ToString() ?? "";
            return "";
        }
    }

    public static (DomainMetrics Metrics, IngestBatchProbe Probe) CreateIngestBatchProbed()
    {
        var factory = new NoOpMeterFactory();
        var metrics = new DomainMetrics(factory);
        return (metrics, new IngestBatchProbe(factory.Meters, metrics));
    }

    internal sealed class IngestBatchProbe : IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly List<int> batches = [];
        private readonly DomainMetrics owned;

        public IngestBatchProbe(IReadOnlyList<Meter> meters, DomainMetrics owned)
        {
            this.owned = owned;
            listener.InstrumentPublished = (instrument, self) =>
            {
                if (meters.Contains(instrument.Meter) && instrument.Name == "reeve_device_ingest_batch_size")
                    self.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<int>((_, value, _, _) =>
            {
                lock (batches) batches.Add(value);
            });
            listener.Start();
        }

        public IReadOnlyList<int> Batches
        {
            get { lock (batches) return [.. batches]; }
        }

        public void Clear()
        {
            lock (batches) batches.Clear();
        }

        public void Dispose()
        {
            listener.Dispose();
            owned.Dispose();
        }
    }

    public static IWorkflowMetrics CreateWorkflowMetrics() => new ReeveWorkflowMetrics(Create());

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        private readonly List<Meter> meters = [];

        public IReadOnlyList<Meter> Meters => meters;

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
