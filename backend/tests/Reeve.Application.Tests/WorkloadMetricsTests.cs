using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Application.Tests;

public sealed class WorkloadMetricsTests : IDisposable
{
    private readonly TestMeterFactory meterFactory;
    private readonly WorkloadMetrics metrics;

    public WorkloadMetricsTests()
    {
        meterFactory = new TestMeterFactory();
        metrics = new WorkloadMetrics(meterFactory);
    }

    [Fact]
    public void Gauge_reports_per_state_counts_with_state_label()
    {
        metrics.SetCountProvider(() => new Dictionary<WorkloadInstanceState, int>
        {
            [WorkloadInstanceState.Healthy] = 3,
            [WorkloadInstanceState.Failed] = 1,
            [WorkloadInstanceState.Suspended] = 2,
        });

        var observed = CollectByState();

        observed["Healthy"].Should().Be(3);
        observed["Failed"].Should().Be(1);
        observed["Suspended"].Should().Be(2);
    }

    [Fact]
    public void Gauge_ignores_the_providers_of_other_metrics_instances()
    {
        using var otherFactory = new TestMeterFactory();
        using var other = new WorkloadMetrics(otherFactory);
        other.SetCountProvider(() => new Dictionary<WorkloadInstanceState, int> { [WorkloadInstanceState.Failed] = 9 });
        metrics.SetCountProvider(() => new Dictionary<WorkloadInstanceState, int> { [WorkloadInstanceState.Failed] = 1 });

        CollectByState()["Failed"].Should().Be(1);
    }

    [Fact]
    public void Gauge_emits_zero_for_states_with_no_instances()
    {
        metrics.SetCountProvider(() => new Dictionary<WorkloadInstanceState, int>
        {
            [WorkloadInstanceState.Healthy] = 1,
        });

        var observed = CollectByState();

        observed["Degraded"].Should().Be(0);
        observed["Unknown"].Should().Be(0);
        observed.Should().ContainKey("Healthy").WhoseValue.Should().Be(1);
    }

    [Fact]
    public void Gauge_with_no_provider_reports_zero_and_does_not_throw()
    {
        var act = () => CollectByState();
        act.Should().NotThrow();

        var observed = CollectByState();
        observed.Values.Should().NotBeEmpty().And.OnlyContain(v => v == 0);
    }

    private Dictionary<string, int> CollectByState()
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        using var listener = new MeterListener();
        listener.InstrumentPublished += (instrument, l) =>
        {
            if (instrument.Name == WorkloadMetrics.InstancesByStateGauge && meterFactory.Owns(instrument))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<int>((instrument, measurement, tags, state) =>
        {
            string? label = null;
            foreach (var t in tags)
            {
                if (t.Key == "state")
                {
                    label = t.Value?.ToString();
                }
            }

            if (label is not null)
            {
                result[label] = measurement;
            }
        });
        listener.Start();
        listener.RecordObservableInstruments();
        return result;
    }

    public void Dispose() => metrics.Dispose();

    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly List<Meter> meters = [];

        public bool Owns(Instrument instrument) => meters.Contains(instrument.Meter);

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in meters)
            {
                meter.Dispose();
            }
        }
    }
}
