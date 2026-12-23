using System.Diagnostics.Metrics;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Metrics;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Metrics;

[Collection(PluginMetersCollection.Name)]
public sealed class PluginMeasurementsTests : IDisposable
{
    private readonly string meterName = "Reeve.Plugins.Test." + Guid.NewGuid().ToString("N");
    private readonly PluginMeasurements measurements = new();
    private readonly MeterListener listener = new();
    private readonly List<Instrument> published = [];
    private readonly List<Instrument> completed = [];
    private readonly List<(string Instrument, double Value, KeyValuePair<string, object?>[] Tags)> heard = [];

    public PluginMeasurementsTests()
    {
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name == meterName)
            {
                published.Add(instrument);
                source.EnableMeasurementEvents(instrument);
            }
        };
        listener.MeasurementsCompleted = (instrument, _) => completed.Add(instrument);
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => heard.Add((instrument.Name, value, tags.ToArray())));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => heard.Add((instrument.Name, value, tags.ToArray())));
        listener.Start();
    }

    public void Dispose()
    {
        measurements.Dispose();
        listener.Dispose();
    }

    [Fact]
    public void Reports_of_one_instrument_go_on_under_the_same_instrument()
    {
        measurements.Record(Report(Declared("requests", MetricInstrumentKind.Counter), 2));
        measurements.Record(Report(Declared("requests", MetricInstrumentKind.Counter), 3));

        published.Should().ContainSingle().Which.Should().BeOfType<Counter<long>>();
        heard.Select(seen => seen.Value).Should().Equal(2, 3);
    }

    [Fact]
    public void An_instrument_is_made_as_it_was_declared()
    {
        var wire = Declared("latency", MetricInstrumentKind.Histogram) with { Integral = false, Unit = "ms", Description = "How long", Tags = [Tag("scope", "\"all\"")], BucketBoundaries = [1, 5.5] };

        measurements.Record(Report(wire, 0.5));

        var histogram = published.Should().ContainSingle().Which.Should().BeOfType<Histogram<double>>().Subject;
        histogram.Unit.Should().Be("ms");
        histogram.Description.Should().Be("How long");
        histogram.Tags.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, object?>("scope", "all"));
        histogram.Advice!.HistogramBucketBoundaries.Should().Equal(1, 5.5);
        histogram.Meter.Version.Should().Be("1.2.3");
    }

    [Fact]
    public void An_observable_instrument_answers_with_what_was_reported_last()
    {
        var wire = Declared("open", MetricInstrumentKind.ObservableGauge);

        measurements.Record(Observed(wire, 7, 8));
        listener.RecordObservableInstruments();
        measurements.Record(Observed(wire, 9));
        listener.RecordObservableInstruments();

        heard.Select(seen => seen.Value).Should().Equal(7, 8, 9);
    }

    [Fact]
    public void Tags_keep_the_type_of_their_value()
    {
        var tags = new[] { Tag("text", "\"a\""), Tag("whole", "3"), Tag("part", "1.5"), Tag("flag", "true"), Tag("none", "null") };

        measurements.Record(Report(Declared("requests", MetricInstrumentKind.Counter), 1, tags));

        heard.Single().Tags.Select(tag => tag.Value).Should().Equal("a", 3L, 1.5, true, null);
    }

    [Theory]
    [InlineData("""{"a":1}""")]
    [InlineData("[1]")]
    public void A_tag_that_is_not_one_value_is_refused_and_nothing_is_recorded(string value)
    {
        var report = Report(Declared("requests", MetricInstrumentKind.Counter), 1, Tag("fine", "1"), Tag("odd", value));

        var refused = Assert.Throws<PoolCallException>(() => measurements.Record(report));

        refused.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
        refused.Message.Should().Contain("odd");
        heard.Should().BeEmpty();
    }

    [Fact]
    public void A_meter_outside_the_names_of_plugins_is_refused()
    {
        var report = Report(Declared("requests", MetricInstrumentKind.Counter), 1);

        var refused = Assert.Throws<PoolCallException>(() => measurements.Record(report with { Meters = [report.Meters[0] with { Name = "Other" }] }));

        refused.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
        refused.Message.Should().Contain("Other").And.Contain(MetricsWireLimits.MeterNamePrefix);
    }

    [Theory]
    [MemberData(nameof(TooLong))]
    public void What_the_backend_would_not_take_is_refused_and_nothing_is_recorded(string what, Func<MetricsReport, MetricsReport> change)
    {
        var report = Report(Declared("requests", MetricInstrumentKind.Counter), 1, Tag("fine", "1"));

        var refused = Assert.Throws<PoolCallException>(() => measurements.Record(change(report)));

        refused.Code.Should().Be(HostFaultCodes.ArgumentInvalid, what);
        published.Should().BeEmpty();
        heard.Should().BeEmpty();
    }

    public static TheoryData<string, Func<MetricsReport, MetricsReport>> TooLong()
    {
        var tags = Enumerable.Range(0, MetricsWireLimits.MaxTagsPerSet + 1).Select(number => Tag("t" + number, "1")).ToArray();
        MetricTag[] key = [Tag(Text(MetricsWireLimits.MaxTagKeyLength), "1")];
        MetricTag[] value = [Tag("tag", $"\"{Text(MetricsWireLimits.MaxTagValueLength)}\"")];
        return new()
        {
            { "meter name", report => Meter(report, meter => meter with { Name = MetricsWireLimits.MeterNamePrefix + Text(MetricsWireLimits.MaxNameLength) }) },
            { "meter version", report => Meter(report, meter => meter with { Version = Text(MetricsWireLimits.MaxNameLength) }) },
            { "meter tags", report => Meter(report, meter => meter with { Tags = tags }) },
            { "name", report => Instrument(report, instrument => instrument with { Name = Text(MetricsWireLimits.MaxNameLength) }) },
            { "unit", report => Instrument(report, instrument => instrument with { Unit = Text(MetricsWireLimits.MaxUnitLength) }) },
            { "description", report => Instrument(report, instrument => instrument with { Description = Text(MetricsWireLimits.MaxDescriptionLength) }) },
            { "instrument tag", report => Instrument(report, instrument => instrument with { Tags = value }) },
            { "boundaries", report => Instrument(report, instrument => instrument with { Kind = MetricInstrumentKind.Histogram, BucketBoundaries = [.. Enumerable.Range(0, MetricsWireLimits.MaxBucketBoundaries + 1).Select(number => (double)number)] }) },
            { "tag key", report => report with { Points = [report.Points[0], report.Points[0] with { Tags = key }] } },
            { "tag value", report => report with { Points = [report.Points[0], report.Points[0] with { Tags = value }] } },
            { "reserved tag", report => report with { Points = [report.Points[0], report.Points[0] with { Tags = [Tag(MetricsWireLimits.ReservedTagKey, "1")] }] } },
            { "tags", report => report with { Points = [report.Points[0], report.Points[0] with { Tags = tags }] } },
        };
    }

    [Fact]
    public void Samples_of_one_observation_are_limited()
    {
        var report = Observed(Declared("open", MetricInstrumentKind.ObservableGauge), [.. Enumerable.Repeat(1d, MetricsWireLimits.MaxSeriesPerInstrument + 1)]);

        Assert.Throws<PoolCallException>(() => measurements.Record(report)).Code.Should().Be(HostFaultCodes.ArgumentInvalid);
    }

    [Fact]
    public void A_report_that_does_not_fit_its_declarations_is_refused_and_nothing_is_recorded()
    {
        var counter = Declared("requests", MetricInstrumentKind.Counter);
        var gauge = Declared("open", MetricInstrumentKind.ObservableGauge) with { InstrumentId = 5 };
        var report = Report(counter, 1) with { Instruments = [counter, gauge] };
        var point = report.Points[0];
        MetricsReport[] odd =
        [
            report with { Points = [point, point with { InstrumentId = 77 }] },
            report with { Points = [point, point with { InstrumentId = 5 }] },
            report with { Observations = [new MetricObservation(77, [])] },
            report with { Observations = [new MetricObservation(4, [])] },
            report with { Instruments = [counter with { MeterId = 77 }] },
            report with { Instruments = [counter, counter] },
            report with { Meters = [report.Meters[0], report.Meters[0]] },
        ];

        foreach (var refused in odd)
        {
            Assert.Throws<PoolCallException>(() => measurements.Record(refused)).Code.Should().Be(HostFaultCodes.ArgumentInvalid);
        }

        heard.Should().BeEmpty();
    }

    [Fact]
    public void Bucket_boundaries_that_do_not_ascend_are_refused()
    {
        var wire = Declared("latency", MetricInstrumentKind.Histogram) with { BucketBoundaries = [5, 1] };

        var refused = Assert.Throws<PoolCallException>(() => measurements.Record(Report(wire, 1)));

        refused.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
    }

    [Fact]
    public void A_plugin_that_names_ever_new_instruments_is_stopped_at_the_limit()
    {
        for (var index = 0; index < MetricsWireLimits.MaxInstruments; index++)
        {
            measurements.Record(Report(Declared("i" + index, MetricInstrumentKind.Counter), 1));
        }

        var refused = Assert.Throws<PoolCallException>(() => measurements.Record(Report(Declared("one-more", MetricInstrumentKind.Counter), 1)));
        measurements.Record(Report(Declared("i0", MetricInstrumentKind.Counter), 1));

        refused.Code.Should().Be(HostFaultCodes.LimitReached);
        heard.Should().HaveCount(MetricsWireLimits.MaxInstruments + 1);
    }

    [Fact]
    public void The_instruments_end_with_the_process()
    {
        measurements.Record(Report(Declared("requests", MetricInstrumentKind.Counter), 1));

        measurements.Dispose();

        completed.Should().Equal(published);
    }

    private static string Text(int limit) => new('x', limit + 1);

    private static MetricsReport Meter(MetricsReport report, Func<MetricMeter, MetricMeter> change) => report with { Meters = [change(report.Meters[0])] };

    private static MetricsReport Instrument(MetricsReport report, Func<MetricInstrument, MetricInstrument> change) => report with { Instruments = [change(report.Instruments[0])] };

    private static MetricTag Tag(string key, string json) => new(key, JsonDocument.Parse(json).RootElement);

    private static MetricInstrument Declared(string name, MetricInstrumentKind kind) => new(4, 9, name, kind, true, null, null, [], null);

    private MetricsReport Report(MetricInstrument instrument, double value, params MetricTag[] tags) =>
        Empty(instrument) with { Points = [new MetricPoint(instrument.InstrumentId, tags, value)] };

    private MetricsReport Observed(MetricInstrument instrument, params double[] values) =>
        Empty(instrument) with { Observations = [new MetricObservation(instrument.InstrumentId, [.. values.Select(value => new MetricSample([], value))])] };

    private MetricsReport Empty(MetricInstrument instrument) =>
        new([new MetricMeter(instrument.MeterId, meterName, "1.2.3", [])], [instrument], [], [], [], 0, Guid.Empty);
}
