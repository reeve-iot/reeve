using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Reeve.PluginHost.Native.Tests.Suite;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class MetricTests(NativeBuild build) : BehaviourTests(build)
{
    private const string Instruments = """
        [
          {"name":"calls","kind":"Counter","integral":true,"unit":"calls","description":"Calls made","tags":{"part":"api"},"points":[{"value":3,"tags":{"ok":true,"code":200,"route":"/a"}},{"value":2}]},
          {"name":"open","kind":"UpDownCounter","integral":true,"points":[{"value":-1}]},
          {"name":"delay","kind":"Histogram","unit":"ms","bucketBoundaries":[1,10.5],"points":[{"value":2.5},{"value":11}]},
          {"name":"level","kind":"Gauge","points":[{"value":0.5}]},
          {"name":"sum","kind":"ObservableCounter","integral":true,"points":[{"value":40,"tags":{"route":"/a"}},{"value":2,"tags":{"route":"/b"}}]},
          {"name":"queue","kind":"ObservableUpDownCounter","points":[{"value":7}]},
          {"name":"heat","kind":"ObservableGauge","points":[{"value":21.5}]}
        ]
        """;

    [Fact]
    public async Task Measurements_of_every_kind_reach_the_host() =>
        (await SameAsync(async plugin =>
        {
            var name = $"Reeve.Plugins.Suite.{Guid.NewGuid():N}";
            using var listener = Listen(plugin, name);
            await plugin.StartAsync();
            await plugin.HostAsync("metrics.report", $$"""{"meters":[{"name":"{{name}}","version":"1.2","tags":{"site":"home"},"instruments":{{Instruments}}}]}""");
            listener.RecordObservableInstruments();
        })).Where(line => line.StartsWith("measured")).Should().HaveCount(10)
            .And.Contain("measured calls Int64 3 [code=200, ok=True, route=/a]")
            .And.Contain("measured heat Double 21.5 []");

    [Fact]
    public async Task Later_reports_go_on_with_the_same_instruments()
    {
        await using var plugin = await StartNativeAsync();
        var name = $"Reeve.Plugins.Suite.{Guid.NewGuid():N}";
        using var listener = Listen(plugin, name);
        await plugin.StartAsync();

        foreach (var seen in new[] { 5, 8 })
        {
            await plugin.HostAsync("metrics.report", $$"""{"meters":[{"name":"{{name}}","instruments":[{"name":"sum","kind":"ObservableCounter","integral":true,"points":[{"value":{{seen}}}]}]}]}""");
            listener.RecordObservableInstruments();
        }

        plugin.Lines.Where(line => line.StartsWith("instrument")).Should().ContainSingle();
        plugin.Lines.Where(line => line.StartsWith("measured")).Should().Equal("measured sum Int64 5 []", "measured sum Int64 8 []");
    }

    [Theory]
    [InlineData("""{"meters":[{"name":"Other","instruments":[]}]}""", "Reeve.Plugins.")]
    [InlineData("""{"meters":[{"name":"Reeve.Plugins.Suite","tags":{"site":["home"]},"instruments":[]}]}""", "The tag site is not")]
    public async Task A_report_the_host_refuses_says_why(string report, string reason)
    {
        await using var plugin = await StartNativeAsync();
        await plugin.StartAsync();

        (await plugin.HostAsync("metrics.report", report))!.Body.Should().StartWith("INVALID_ARGUMENT").And.Contain(reason);
    }

    private static MeterListener Listen(Side plugin, string meter)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, listening) =>
            {
                if (instrument.Meter.Name == meter)
                {
                    plugin.Host.Transcript.Add($"instrument {instrument.GetType().Name} {instrument.Name} {instrument.Unit} {instrument.Description} {Text(instrument.Tags)} of {instrument.Meter.Version} {Text(instrument.Meter.Tags)} {Boundaries(instrument)}");
                    listening.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Measured(plugin, instrument, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Measured(plugin, instrument, value, tags));
        listener.Start();
        return listener;
    }

    private static void Measured<T>(Side plugin, Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        where T : struct =>
        plugin.Host.Transcript.Add(FormattableString.Invariant($"measured {instrument.Name} {typeof(T).Name} {value} {Text(tags.ToArray())}"));

    private static string Boundaries(Instrument instrument) =>
        instrument is Histogram<double> { Advice.HistogramBucketBoundaries: { } boundaries } ? FormattableString.Invariant($"{boundaries[0]} {boundaries[1]}") : string.Empty;

    private static string Text(IEnumerable<KeyValuePair<string, object?>>? tags) =>
        $"[{string.Join(", ", (tags ?? []).OrderBy(tag => tag.Key, StringComparer.Ordinal).Select(tag => $"{tag.Key}={tag.Value}"))}]";
}
