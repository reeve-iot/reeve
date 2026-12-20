using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class MetricsWireTests
{
    private static JsonElement Element(string json) => JsonElement.Parse(json);

    [Fact]
    public void A_report_with_every_member_survives_the_wire()
    {
        var tags = new[]
        {
            new MetricTag("text", Element("\"kitchen\"")),
            new MetricTag("number", Element("2.5")),
            new MetricTag("yes", Element("true")),
            new MetricTag("no", Element("false")),
            new MetricTag("nothing", Element("null")),
        };
        var report = new MetricsReport(
            [new MetricMeter(1, "Reeve.Plugins.Demo", "1.2.3", tags), new MetricMeter(2, "Reeve.Plugins.Other", null, [])],
            [
                new MetricInstrument(1, 1, "demo.requests", MetricInstrumentKind.Counter, true, "{request}", "Requests served", tags, null),
                new MetricInstrument(2, 1, "demo.latency", MetricInstrumentKind.Histogram, false, "s", null, [], [0.1, 0.5, 2]),
                new MetricInstrument(3, 2, "demo.level", MetricInstrumentKind.ObservableGauge, false, null, null, [], null),
            ],
            [new MetricPoint(1, tags, 7), new MetricPoint(2, [], 0.25)],
            [new MetricObservation(3, [new MetricSample(tags, 1.5), new MetricSample([], -2)]), new MetricObservation(3, [])],
            [2, 3],
            4,
            Guid.Parse("00000000-0000-0000-0000-000000000009"));

        var json = JsonSerializer.Serialize(report, PoolPluginJson.Default.MetricsReport);
        var back = JsonSerializer.Deserialize(json, PoolPluginJson.Default.MetricsReport)!;

        back.Dropped.Should().Be(4);
        back.Incarnation.Should().Be(report.Incarnation);
        back.Completed.Should().Equal(2, 3);
        back.Meters.Should().HaveCount(2);
        back.Meters.Select(meter => (meter.MeterId, meter.Name, meter.Version)).Should().Equal((1, "Reeve.Plugins.Demo", "1.2.3"), (2, "Reeve.Plugins.Other", null));
        Raw(back.Meters[0].Tags).Should().Equal(Raw(tags));
        back.Meters[1].Tags.Should().BeEmpty();
        back.Instruments.Select(instrument => (instrument.InstrumentId, instrument.MeterId, instrument.Name, instrument.Kind, instrument.Integral, instrument.Unit, instrument.Description))
            .Should().Equal(report.Instruments.Select(instrument => (instrument.InstrumentId, instrument.MeterId, instrument.Name, instrument.Kind, instrument.Integral, instrument.Unit, instrument.Description)));
        Raw(back.Instruments[0].Tags).Should().Equal(Raw(tags));
        back.Instruments[0].BucketBoundaries.Should().BeNull();
        back.Instruments[1].BucketBoundaries.Should().Equal(0.1, 0.5, 2);
        back.Points.Select(point => (point.InstrumentId, point.Value)).Should().Equal((1, 7d), (2, 0.25));
        Raw(back.Points[0].Tags).Should().Equal(Raw(tags));
        back.Observations.Should().HaveCount(2);
        back.Observations[0].InstrumentId.Should().Be(3);
        back.Observations[0].Samples.Select(sample => sample.Value).Should().Equal(1.5, -2);
        Raw(back.Observations[0].Samples[0].Tags).Should().Equal(Raw(tags));
        back.Observations[1].Samples.Should().BeEmpty();
    }

    [Fact]
    public void A_report_with_an_unknown_member_is_refused()
    {
        var json = """{"meters":[],"instruments":[],"points":[],"observations":[],"completed":[],"dropped":0,"extra":1}""";

        var read = () => JsonSerializer.Deserialize(json, PoolPluginJson.Default.MetricsReport);

        read.Should().Throw<JsonException>();
    }

    private static List<string> Raw(IReadOnlyList<MetricTag> tags) => tags.Select(tag => tag.Key + "=" + tag.Value.GetRawText()).ToList();
}
