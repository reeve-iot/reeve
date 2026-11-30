using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Reeve.Application.Telemetry;

namespace Reeve.Application.Tests;

public sealed class SignalRTelemetryTests : IDisposable
{
    private readonly TestMeterFactory meterFactory;
    private readonly DomainMetrics metrics;
    private readonly List<(string Name, long Value, IReadOnlyList<KeyValuePair<string, object?>> Tags)> recorded = new();
    private readonly MeterListener listener;

    public SignalRTelemetryTests()
    {
        meterFactory = new TestMeterFactory();
        metrics = new DomainMetrics(meterFactory);

        listener = new MeterListener();
        listener.InstrumentPublished += (instrument, l) =>
        {
            if (meterFactory.OwnsMeter(instrument.Meter))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, state) =>
        {
            var tagList = new List<KeyValuePair<string, object?>>(tags.Length);
            for (int i = 0; i < tags.Length; i++)
            {
                tagList.Add(tags[i]);
            }
            lock (recorded)
            {
                recorded.Add((instrument.Name, measurement, tagList));
            }
        });
        listener.Start();
    }

    [Fact]
    public void RecordSignalRMessageSent_filteredTrue_emitsLabel()
    {
        metrics.RecordSignalRMessageSent(filtered: true);

        var hit = recorded.Should().ContainSingle(r =>
            r.Name == "reeve_signalr_messages_sent_total" && r.Value == 1).Subject;
        hit.Tags.Should().ContainEquivalentOf(
            new KeyValuePair<string, object?>("filtered", true));
    }

    [Fact]
    public void RecordSignalRMessageSent_filteredFalse_emitsLabel()
    {
        metrics.RecordSignalRMessageSent(filtered: false);

        var hit = recorded.Should().ContainSingle(r =>
            r.Name == "reeve_signalr_messages_sent_total" && r.Value == 1).Subject;
        hit.Tags.Should().ContainEquivalentOf(
            new KeyValuePair<string, object?>("filtered", false));
    }

    [Fact]
    public void RecordSignalRMessageSent_filteredCounter_isIndependent_perCall()
    {
        metrics.RecordSignalRMessageSent(filtered: false);
        metrics.RecordSignalRMessageSent(filtered: true);
        metrics.RecordSignalRMessageSent(filtered: false);

        var filteredTrue = recorded.Count(r => r.Name == "reeve_signalr_messages_sent_total" &&
            r.Tags.Any(t => t.Key == "filtered" && (bool)t.Value! == true));
        var filteredFalse = recorded.Count(r => r.Name == "reeve_signalr_messages_sent_total" &&
            r.Tags.Any(t => t.Key == "filtered" && (bool)t.Value! == false));

        filteredTrue.Should().Be(1);
        filteredFalse.Should().Be(2);
    }

    public void Dispose()
    {
        listener.Dispose();
        metrics.Dispose();
    }

    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly List<Meter> meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            meters.Add(meter);
            return meter;
        }

        public bool OwnsMeter(Meter candidate) => meters.Contains(candidate);

        public void Dispose()
        {
            foreach (var meter in meters)
            {
                meter.Dispose();
            }
        }
    }
}
