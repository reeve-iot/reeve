using System.Diagnostics.Metrics;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Metrics;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Metrics;

public sealed class PooledPluginMetersTests
{
    private const string MeterName = "Reeve.Plugins.MirrorTest";
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    public static TheoryData<MetricInstrumentKind, Type> Kinds => new()
    {
        { MetricInstrumentKind.Counter, typeof(Counter<>) },
        { MetricInstrumentKind.UpDownCounter, typeof(UpDownCounter<>) },
        { MetricInstrumentKind.Histogram, typeof(Histogram<>) },
        { MetricInstrumentKind.Gauge, typeof(Gauge<>) },
        { MetricInstrumentKind.ObservableCounter, typeof(ObservableCounter<>) },
        { MetricInstrumentKind.ObservableUpDownCounter, typeof(ObservableUpDownCounter<>) },
        { MetricInstrumentKind.ObservableGauge, typeof(ObservableGauge<>) },
    };

    public static TheoryData<string> Refusals => [.. Offenders.Keys];

    private static Dictionary<string, MetricsReport> Offenders { get; } = BuildOffenders();

    [Fact]
    public async Task A_reported_counter_is_recorded_on_a_meter_of_the_same_name()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();

        await rig.ReportAsync(new MetricsReport(
            [new MetricMeter(1, MeterName, "1.2.3", [Tag("instance", "a")])],
            [new MetricInstrument(1, 1, "reeve_mirror_total", MetricInstrumentKind.Counter, true, "{commands}", "Counts commands.", [Tag("kind", "demo")], null)],
            [new MetricPoint(1, [Tag("command", "on")], 3)],
            [],
            [],
            0));

        var instrument = recorder.Published.Should().ContainSingle().Which;
        instrument.Meter.Name.Should().Be(MeterName);
        instrument.Meter.Version.Should().Be("1.2.3");
        instrument.Meter.Tags!.Should().Equal([new KeyValuePair<string, object?>("instance", "a")]);
        instrument.Name.Should().Be("reeve_mirror_total");
        instrument.Unit.Should().Be("{commands}");
        instrument.Description.Should().Be("Counts commands.");
        instrument.Tags!.Should().Equal([new KeyValuePair<string, object?>("kind", "demo")]);
        var measurement = recorder.Measurements.Should().ContainSingle().Which;
        measurement.Instrument.Should().Be("reeve_mirror_total");
        measurement.Value.Should().Be(3);
        measurement.Tags.Should().Equal(new Dictionary<string, object?> { ["command"] = "on" });
    }

    [Fact]
    public async Task A_tag_value_keeps_the_kind_it_was_sent_with()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();

        await rig.ReportAsync(new MetricsReport(
            [new MetricMeter(1, MeterName, null, [])],
            [Counter(1, 1)],
            [new MetricPoint(1, [Tag("text", "x"), Tag("flag", true), Tag("whole", 7L), Tag("fraction", 1.5), Tag("none", null)], 1)],
            [],
            [],
            0));

        recorder.Measurements.Should().ContainSingle().Which.Tags.Should().Equal(new Dictionary<string, object?>
        {
            ["text"] = "x",
            ["flag"] = true,
            ["whole"] = 7L,
            ["fraction"] = 1.5,
            ["none"] = null,
        });
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task An_integral_instrument_is_created_over_long_and_the_others_over_double(MetricInstrumentKind kind, Type definition)
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();

        await rig.ReportAsync(new MetricsReport(
            [new MetricMeter(1, MeterName, null, [])],
            [Of(1, kind, true, "integral"), Of(2, kind, false, "fractional")],
            [],
            [],
            [],
            0));

        recorder.Published.Should().HaveCount(2);
        var integral = recorder.Published.Single(instrument => instrument.Name == "integral").GetType();
        var fractional = recorder.Published.Single(instrument => instrument.Name == "fractional").GetType();
        integral.GetGenericTypeDefinition().Should().Be(definition);
        integral.GetGenericArguments().Should().Equal(typeof(long));
        fractional.GetGenericTypeDefinition().Should().Be(definition);
        fractional.GetGenericArguments().Should().Equal(typeof(double));
    }

    [Fact]
    public async Task A_histogram_keeps_its_bucket_boundaries()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();

        await rig.ReportAsync(new MetricsReport(
            [new MetricMeter(1, MeterName, null, [])],
            [
                Of(1, MetricInstrumentKind.Histogram, false, "fractional") with { BucketBoundaries = [0.5, 1.5, 10] },
                Of(2, MetricInstrumentKind.Histogram, true, "integral") with { BucketBoundaries = [1, 5, 25] },
            ],
            [],
            [],
            [],
            0));

        ((Histogram<double>)recorder.Published.Single(instrument => instrument.Name == "fractional")).Advice!.HistogramBucketBoundaries
            .Should().Equal(0.5, 1.5, 10);
        ((Histogram<long>)recorder.Published.Single(instrument => instrument.Name == "integral")).Advice!.HistogramBucketBoundaries
            .Should().Equal(1L, 5L, 25L);
    }

    [Fact]
    public async Task An_observation_replaces_the_previous_one()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();
        await rig.ReportAsync(new MetricsReport(
            [new MetricMeter(1, MeterName, null, [])],
            [Of(1, MetricInstrumentKind.ObservableGauge, false, "level")],
            [],
            [new MetricObservation(1, [new MetricSample([Tag("room", "a")], 1), new MetricSample([Tag("room", "b")], 2)])],
            [],
            0));
        await rig.ReportAsync(Observing(new MetricSample([Tag("room", "c")], 5)));

        recorder.Poll();

        recorder.TakeMeasurements().Select(measurement => (measurement.Tags["room"], measurement.Value)).Should().Equal(("c", 5d));

        await rig.ReportAsync(Observing());
        recorder.Poll();

        recorder.TakeMeasurements().Should().BeEmpty();
    }

    [Fact]
    public async Task An_observation_is_readable_until_it_is_replaced()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();
        await rig.ReportAsync(new MetricsReport(
            [new MetricMeter(1, MeterName, null, [])],
            [Of(1, MetricInstrumentKind.ObservableCounter, true, "total")],
            [],
            [new MetricObservation(1, [new MetricSample([], 4)])],
            [],
            0));

        recorder.Poll();
        recorder.Poll();

        recorder.TakeMeasurements().Select(measurement => measurement.Value).Should().Equal(4d, 4d);
    }

    [Fact]
    public async Task Two_meters_of_one_name_are_mirrored_as_two_meters()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();
        await rig.ReportAsync(new MetricsReport(
            [new MetricMeter(1, MeterName, null, [Tag("instance", "a")]), new MetricMeter(2, MeterName, null, [Tag("instance", "b")])],
            [Counter(1, 1), Counter(2, 2)],
            [new MetricPoint(1, [], 1), new MetricPoint(2, [], 10)],
            [],
            [],
            0));

        await rig.ReportAsync(new MetricsReport([], [], [new MetricPoint(1, [], 1)], [], [1], 0));
        await rig.ReportAsync(new MetricsReport([], [], [new MetricPoint(2, [], 10)], [], [], 0));

        recorder.Published.Select(instrument => instrument.Meter.Tags!.Single().Value).Should().BeEquivalentTo(["a", "b"]);
        recorder.CompletedCount.Should().Be(1);
        recorder.Measurements.Select(measurement => measurement.Value).Should().Equal(1d, 10d, 1d, 10d);
        rig.Mirror.MeterCount.Should().Be(1);
    }

    [Fact]
    public async Task A_completed_instrument_never_reports_again_and_its_meter_is_disposed_with_the_last_one()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();
        await rig.ReportAsync(new MetricsReport(
            [new MetricMeter(1, MeterName, null, [])],
            [Counter(1, 1, "first_total"), Counter(2, 1, "second_total")],
            [],
            [],
            [],
            0));

        await rig.ReportAsync(new MetricsReport([], [], [], [], [1], 0));
        var afterFirst = recorder.CompletedCount;
        var late = () => rig.ReportAsync(new MetricsReport([], [], [new MetricPoint(1, [], 1)], [], [], 0));
        (await late.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        await rig.ReportAsync(new MetricsReport([], [], [], [], [2], 0));

        afterFirst.Should().Be(0);
        recorder.Measurements.Should().BeEmpty();
        recorder.CompletedCount.Should().Be(2);
        rig.Mirror.MeterCount.Should().Be(0);
        rig.Mirror.InstrumentCount.Should().Be(0);
    }

    [Fact]
    public async Task A_completed_observable_instrument_reports_nothing_while_its_meter_lives_on()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();
        await rig.ReportAsync(new MetricsReport(
            [new MetricMeter(1, MeterName, null, [])],
            [Of(1, MetricInstrumentKind.ObservableGauge, false, "first"), Of(2, MetricInstrumentKind.ObservableGauge, false, "second")],
            [],
            [new MetricObservation(1, [new MetricSample([], 1)]), new MetricObservation(2, [new MetricSample([], 2)])],
            [],
            0));
        recorder.Poll();
        recorder.TakeMeasurements().Select(measurement => measurement.Instrument).Should().BeEquivalentTo(["first", "second"]);

        await rig.ReportAsync(new MetricsReport([], [], [], [], [1], 0));
        recorder.Poll();

        recorder.TakeMeasurements().Select(measurement => (measurement.Instrument, measurement.Value)).Should().Equal(("second", 2d));
        rig.Mirror.MeterCount.Should().Be(1);
    }

    [Fact]
    public async Task A_report_that_changes_a_held_meter_and_declares_new_ones_creates_nothing()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();
        await rig.ReportAsync(new MetricsReport([new MetricMeter(1, MeterName, "1", [])], [Counter(1, 1)], [], [], [], 0));
        var published = recorder.Published.Count;

        var changed = () => rig.Mirror.Apply(new MetricsReport(
            [new MetricMeter(1, MeterName, "2", []), new MetricMeter(2, MeterName, null, [])],
            [Counter(2, 2)],
            [new MetricPoint(1, [], 1)],
            [],
            [],
            0));

        changed.Should().Throw<PoolCallException>().Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        recorder.Published.Should().HaveCount(published);
        recorder.Measurements.Should().BeEmpty();
        rig.Mirror.MeterCount.Should().Be(1);
        rig.Mirror.InstrumentCount.Should().Be(1);
    }

    [Fact]
    public async Task A_point_and_the_completion_of_its_instrument_in_one_report_record_the_point()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();
        await rig.ReportAsync(new MetricsReport([new MetricMeter(1, MeterName, null, [])], [Counter(1, 1)], [], [], [], 0));

        await rig.ReportAsync(new MetricsReport([], [], [new MetricPoint(1, [], 2)], [], [1], 0));

        recorder.Measurements.Should().ContainSingle().Which.Value.Should().Be(2);
        recorder.CompletedCount.Should().Be(1);
    }

    [Fact]
    public async Task The_meters_of_a_replica_are_disposed_when_its_session_ends()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();
        await rig.ReportAsync(new MetricsReport(
            [new MetricMeter(1, MeterName, null, [])],
            [Counter(1, 1, "first_total"), Counter(2, 1, "second_total")],
            [],
            [],
            [],
            0));
        var ended = recorder.CompletedAsync(2);

        await rig.EndAsync();
        await ended.WaitAsync(Guard);

        recorder.CompletedCount.Should().Be(2);
        rig.Mirror.MeterCount.Should().Be(0);
        rig.Meters.MirrorOf(rig.ReplicaId).Should().BeNull();
    }

    [Fact]
    public async Task A_report_applied_after_the_session_ended_records_nothing()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();
        await rig.ReportAsync(new MetricsReport([new MetricMeter(1, MeterName, null, [])], [Counter(1, 1)], [], [], [], 0));
        var ended = recorder.CompletedAsync(1);
        await rig.EndAsync();
        await ended.WaitAsync(Guard);

        rig.Mirror.Apply(new MetricsReport([new MetricMeter(2, MeterName, null, [])], [Counter(2, 2)], [new MetricPoint(2, [], 1)], [], [], 0));

        recorder.Published.Should().HaveCount(1);
        recorder.Measurements.Should().BeEmpty();
    }

    [Fact]
    public async Task Two_replicas_use_the_same_identifiers_without_meeting()
    {
        var logger = new Plugins.RecordingLogger<PooledPluginMeters>();
        using var meters = new PooledPluginMeters(logger);
        await using var first = new Rig(meters);
        await using var second = new Rig(meters);
        using var firstRecorder = first.Record();
        using var secondRecorder = second.Record();

        await first.ReportAsync(new MetricsReport([new MetricMeter(1, MeterName, null, [Tag("replica", "first")])], [Counter(1, 1)], [new MetricPoint(1, [], 1)], [], [], 0));
        await second.ReportAsync(new MetricsReport([new MetricMeter(1, MeterName, null, [Tag("replica", "second")])], [Counter(1, 1)], [new MetricPoint(1, [], 20)], [], [], 0));
        var ended = firstRecorder.CompletedAsync(1);
        await first.EndAsync();
        await ended.WaitAsync(Guard);
        await second.ReportAsync(new MetricsReport([], [], [new MetricPoint(1, [], 20)], [], [], 0));

        firstRecorder.Measurements.Select(measurement => measurement.Value).Should().Equal(1d);
        secondRecorder.Measurements.Select(measurement => measurement.Value).Should().Equal(20d, 20d);
        secondRecorder.CompletedCount.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_report_outside_the_limits_is_refused_whole(string refusal)
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();
        var apply = () => rig.Mirror.Apply(Offenders[refusal]);

        apply.Should().Throw<PoolCallException>().Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        recorder.Published.Should().BeEmpty();
        recorder.Measurements.Should().BeEmpty();
        rig.Mirror.MeterCount.Should().Be(0);
        rig.Mirror.InstrumentCount.Should().Be(0);
    }

    [Fact]
    public async Task A_refused_report_reaches_the_pool_as_a_malformed_request()
    {
        await using var rig = new Rig();

        var call = () => rig.ReportAsync(new MetricsReport([], [], [], [], [], -1));

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
    }

    [Fact]
    public async Task A_declaration_repeated_with_the_same_content_is_not_applied_twice()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();
        var declaration = new MetricsReport(
            [new MetricMeter(1, MeterName, "1", [Tag("instance", "a")])],
            [Counter(1, 1) with { Tags = [Tag("kind", "demo")], BucketBoundaries = null }],
            [new MetricPoint(1, [], 1)],
            [],
            [],
            0);

        await rig.ReportAsync(declaration);
        await rig.ReportAsync(declaration);

        recorder.Published.Should().HaveCount(1);
        recorder.Measurements.Select(measurement => measurement.Value).Should().Equal(1d, 1d);
        rig.Mirror.MeterCount.Should().Be(1);
        rig.Mirror.InstrumentCount.Should().Be(1);
    }

    [Fact]
    public async Task A_report_applied_twice_is_accepted_the_second_time_and_records_nothing_more()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();
        await rig.ReportAsync(new MetricsReport([new MetricMeter(1, MeterName, null, [])], [Counter(1, 1)], [], [], [], 0));
        var applied = new MetricsReport([], [], [new MetricPoint(1, [], 1)], [], [1], 0);
        var retry = new MetricsReport([new MetricMeter(1, MeterName, null, [])], [Counter(1, 1)], [], [], [1], 0);
        await rig.ReportAsync(applied);
        var measured = recorder.Measurements.Count;

        await rig.ReportAsync(retry);

        recorder.Measurements.Should().HaveCount(measured);
        rig.Mirror.MeterCount.Should().Be(0);
        rig.Mirror.InstrumentCount.Should().Be(0);
    }

    [Fact]
    public async Task A_held_identifier_declared_again_with_other_content_is_refused_whole()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();
        await rig.ReportAsync(new MetricsReport([new MetricMeter(1, MeterName, null, [])], [Counter(1, 1)], [], [], [], 0));

        var otherMeter = () => rig.ReportAsync(new MetricsReport([new MetricMeter(1, MeterName, "2", [])], [], [new MetricPoint(1, [], 1)], [], [], 0));
        var otherInstrument = () => rig.ReportAsync(new MetricsReport([], [Counter(1, 1, "renamed_total")], [new MetricPoint(1, [], 1)], [], [], 0));

        (await otherMeter.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        (await otherInstrument.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        recorder.Measurements.Should().BeEmpty();
    }

    [Fact]
    public async Task A_completion_of_an_instrument_the_replica_does_not_hold_changes_nothing()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();
        await rig.ReportAsync(new MetricsReport([new MetricMeter(1, MeterName, null, [])], [Counter(1, 1)], [], [], [], 0));

        await rig.ReportAsync(new MetricsReport([], [], [], [], [99, 99], 0));
        await rig.ReportAsync(new MetricsReport([], [], [new MetricPoint(1, [], 1)], [], [], 0));

        recorder.Measurements.Should().ContainSingle();
        recorder.CompletedCount.Should().Be(0);
    }

    [Fact]
    public async Task An_instrument_declared_again_together_with_its_completion_is_created_and_completed_without_recording()
    {
        await using var rig = new Rig();
        using var recorder = rig.Record();
        var declaration = new MetricsReport([new MetricMeter(1, MeterName, null, [])], [Counter(1, 1)], [], [], [1], 0);
        await rig.ReportAsync(declaration);

        await rig.ReportAsync(declaration);

        recorder.Published.Should().HaveCount(2);
        recorder.CompletedCount.Should().Be(2);
        recorder.Measurements.Should().BeEmpty();
        rig.Mirror.MeterCount.Should().Be(0);
    }

    [Fact]
    public async Task The_limits_are_checked_against_the_replica_as_it_is_after_the_report()
    {
        await using var rig = new Rig();
        await rig.ReportAsync(new MetricsReport(
            [new MetricMeter(1, MeterName, null, [])],
            [.. Enumerable.Range(1, MetricsWireLimits.MaxInstruments).Select(id => Counter(id, 1, $"counter_{id}_total"))],
            [],
            [],
            [],
            0));

        var over = () => rig.ReportAsync(new MetricsReport([], [Counter(MetricsWireLimits.MaxInstruments + 1, 1, "over_total")], [], [], [], 0));
        await rig.ReportAsync(new MetricsReport([], [Counter(MetricsWireLimits.MaxInstruments + 1, 1, "replacing_total")], [], [], [1], 0));

        (await over.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        rig.Mirror.InstrumentCount.Should().Be(MetricsWireLimits.MaxInstruments);
    }

    [Fact]
    public async Task A_meter_may_be_replaced_by_another_in_one_report_at_the_meter_limit()
    {
        await using var rig = new Rig();
        await rig.ReportAsync(new MetricsReport(
            [.. Enumerable.Range(1, MetricsWireLimits.MaxMeters).Select(id => new MetricMeter(id, MeterName, null, [Tag("n", id)]))],
            [.. Enumerable.Range(1, MetricsWireLimits.MaxMeters).Select(id => Counter(id, id))],
            [],
            [],
            [],
            0));

        await rig.ReportAsync(new MetricsReport(
            [new MetricMeter(MetricsWireLimits.MaxMeters + 1, MeterName, null, [])],
            [Counter(MetricsWireLimits.MaxMeters + 1, MetricsWireLimits.MaxMeters + 1)],
            [],
            [],
            [1],
            0));

        rig.Mirror.MeterCount.Should().Be(MetricsWireLimits.MaxMeters);
    }

    [Fact]
    public async Task A_dropped_count_is_logged_as_a_warning()
    {
        var logger = new Plugins.RecordingLogger<PooledPluginMeters>();
        using var meters = new PooledPluginMeters(logger);
        await using var rig = new Rig(meters);

        await rig.ReportAsync(new MetricsReport([], [], [], [], [], 7));

        var warning = logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Which;
        warning.Message.Should().Contain("7");
    }

    [Fact]
    public async Task A_report_without_dropped_measurements_logs_nothing()
    {
        var logger = new Plugins.RecordingLogger<PooledPluginMeters>();
        using var meters = new PooledPluginMeters(logger);
        await using var rig = new Rig(meters);

        await rig.ReportAsync(new MetricsReport([], [], [], [], [], 0));

        logger.Entries.Should().BeEmpty();
    }

    private static MetricTag Tag(string key, object? value) => new(key, JsonSerializer.SerializeToElement(value));

    private static MetricTag ArrayTag(string key) => new(key, JsonDocument.Parse("[1]").RootElement.Clone());

    private static MetricTag ObjectTag(string key) => new(key, JsonDocument.Parse("{\"a\":1}").RootElement.Clone());

    private static MetricInstrument Counter(int id, int meterId, string name = "reeve_mirror_total") =>
        new(id, meterId, name, MetricInstrumentKind.Counter, true, null, null, [], null);

    private static MetricInstrument Of(int id, MetricInstrumentKind kind, bool integral, string name) =>
        new(id, 1, name, kind, integral, null, null, [], null);

    private static MetricInstrument Spread(bool integral, params double[] boundaries) =>
        Of(2, MetricInstrumentKind.Histogram, integral, "spread") with { BucketBoundaries = boundaries };

    private static MetricsReport Observing(params MetricSample[] samples) =>
        new([], [], [], [new MetricObservation(1, samples)], [], 0);

    private static MetricsReport Valid(
        IReadOnlyList<MetricMeter>? meters = null,
        IReadOnlyList<MetricInstrument>? instruments = null,
        IReadOnlyList<MetricPoint>? points = null,
        IReadOnlyList<MetricObservation>? observations = null,
        IReadOnlyList<int>? completed = null,
        long dropped = 0) =>
        new(
            [new MetricMeter(1, "Reeve.Plugins.Valid", null, []), .. meters ?? []],
            [Counter(1, 1, "valid_total"), .. instruments ?? []],
            [new MetricPoint(1, [], 1), .. points ?? []],
            observations ?? [],
            completed ?? [],
            dropped);

    private static string Long(int length) => new('x', length);

    private static Dictionary<string, MetricsReport> BuildOffenders()
    {
        var tooManyTags = Enumerable.Range(0, MetricsWireLimits.MaxTagsPerSet + 1).Select(index => Tag($"k{index}", "v")).ToArray();
        var observable = Of(2, MetricInstrumentKind.ObservableGauge, false, "observable");
        var gauge = Of(2, MetricInstrumentKind.Gauge, false, "level");
        return new Dictionary<string, MetricsReport>
        {
            ["a meter identifier that is zero"] = Valid(meters: [new MetricMeter(0, MeterName, null, [])]),
            ["a meter identifier that is negative"] = Valid(meters: [new MetricMeter(-1, MeterName, null, [])]),
            ["an instrument identifier that is zero"] = Valid(instruments: [Counter(0, 1)]),
            ["a completion identifier that is zero"] = Valid(completed: [0]),
            ["a meter declared twice"] = Valid(meters: [new MetricMeter(2, MeterName, null, []), new MetricMeter(2, MeterName, null, [])]),
            ["an instrument declared twice"] = Valid(instruments: [Counter(2, 1), Counter(2, 1)]),
            ["an instrument of an unknown meter"] = Valid(instruments: [Counter(2, 9)]),
            ["a point of an unknown instrument"] = Valid(points: [new MetricPoint(9, [], 1)]),
            ["an observation of an unknown instrument"] = Valid(observations: [new MetricObservation(9, [])]),
            ["a point of an observable instrument"] = Valid(instruments: [observable], points: [new MetricPoint(2, [], 1)]),
            ["an observation of a synchronous instrument"] = Valid(instruments: [gauge], observations: [new MetricObservation(2, [])]),
            ["a meter name without the prefix"] = Valid(meters: [new MetricMeter(2, "Other.Meter", null, [])]),
            ["a meter name over its limit"] = Valid(meters: [new MetricMeter(2, MetricsWireLimits.MeterNamePrefix + Long(MetricsWireLimits.MaxNameLength), null, [])]),
            ["an instrument name over its limit"] = Valid(instruments: [Counter(2, 1, Long(MetricsWireLimits.MaxNameLength + 1))]),
            ["a unit over its limit"] = Valid(instruments: [Counter(2, 1) with { Unit = Long(MetricsWireLimits.MaxUnitLength + 1) }]),
            ["a description over its limit"] = Valid(instruments: [Counter(2, 1) with { Description = Long(MetricsWireLimits.MaxDescriptionLength + 1) }]),
            ["a meter tag set over its limit"] = Valid(meters: [new MetricMeter(2, MeterName, null, tooManyTags)]),
            ["an instrument tag set over its limit"] = Valid(instruments: [Counter(2, 1) with { Tags = tooManyTags }]),
            ["a point tag set over its limit"] = Valid(points: [new MetricPoint(1, tooManyTags, 1)]),
            ["a meter tag key over its limit"] = Valid(meters: [new MetricMeter(2, MeterName, null, [Tag(Long(MetricsWireLimits.MaxTagKeyLength + 1), "v")])]),
            ["a point tag key over its limit"] = Valid(points: [new MetricPoint(1, [Tag(Long(MetricsWireLimits.MaxTagKeyLength + 1), "v")], 1)]),
            ["a string tag value over its limit"] = Valid(points: [new MetricPoint(1, [Tag("k", Long(MetricsWireLimits.MaxTagValueLength + 1))], 1)]),
            ["a tag value that is an array"] = Valid(points: [new MetricPoint(1, [ArrayTag("k")], 1)]),
            ["a tag value that is an object"] = Valid(meters: [new MetricMeter(2, MeterName, null, [ObjectTag("k")])]),
            ["a sample tag value that is an array"] = Valid(instruments: [observable], observations: [new MetricObservation(2, [new MetricSample([ArrayTag("k")], 1)])]),
            ["a boundary list over its limit"] = Valid(instruments: [Of(2, MetricInstrumentKind.Histogram, false, "spread") with { BucketBoundaries = [.. Enumerable.Range(1, MetricsWireLimits.MaxBucketBoundaries + 1).Select(index => (double)index)] }]),
            ["a boundary that is not a number"] = Valid(instruments: [Spread(false, 1, double.NaN)]),
            ["a boundary that is infinite"] = Valid(instruments: [Spread(false, 1, double.PositiveInfinity)]),
            ["boundaries that descend"] = Valid(instruments: [Spread(false, 5, 1)]),
            ["boundaries that repeat"] = Valid(instruments: [Spread(false, 1, 1)]),
            ["a fractional boundary of an integral instrument"] = Valid(instruments: [Spread(true, 1, 2.5)]),
            ["a boundary beyond 2^53 on an integral instrument"] = Valid(instruments: [Spread(true, 1, 9007199254740994d)]),
            ["an instrument tag key over its limit"] = Valid(instruments: [Counter(2, 1) with { Tags = [Tag(Long(MetricsWireLimits.MaxTagKeyLength + 1), "v")] }]),
            ["an instrument identifier that is negative"] = Valid(instruments: [Counter(-1, 1)]),
            ["a completion identifier that is negative"] = Valid(completed: [-1]),
            ["a meter version over its limit"] = Valid(meters: [new MetricMeter(2, MeterName, Long(MetricsWireLimits.MaxNameLength + 1), [])]),
            ["a fractional sample on an integral instrument"] = Valid(instruments: [Of(2, MetricInstrumentKind.ObservableGauge, true, "whole")], observations: [new MetricObservation(2, [new MetricSample([], 1.5)])]),
            ["an observation over the series limit"] = Valid(instruments: [observable], observations: [new MetricObservation(2, [.. Enumerable.Range(0, MetricsWireLimits.MaxSeriesPerInstrument + 1).Select(index => new MetricSample([], index))])]),
            ["a point value that is not a number"] = Valid(points: [new MetricPoint(1, [], double.NaN)]),
            ["a point value that is infinite"] = Valid(points: [new MetricPoint(1, [], double.PositiveInfinity)]),
            ["a sample value that is not a number"] = Valid(instruments: [observable], observations: [new MetricObservation(2, [new MetricSample([], double.NaN)])]),
            ["a fraction on an integral instrument"] = Valid(points: [new MetricPoint(1, [], 1.5)]),
            ["a value beyond 2^53 on an integral instrument"] = Valid(points: [new MetricPoint(1, [], 9007199254740994d)]),
            ["a negative counter point"] = Valid(points: [new MetricPoint(1, [], -1)]),
            ["a negative dropped count"] = Valid(dropped: -1),
            ["more meters than the limit"] = Valid(meters: [.. Enumerable.Range(2, MetricsWireLimits.MaxMeters).Select(id => new MetricMeter(id, MeterName, null, []))]),
            ["more instruments than the limit"] = Valid(instruments: [.. Enumerable.Range(2, MetricsWireLimits.MaxInstruments).Select(id => Counter(id, 1, $"counter_{id}_total"))]),
        };
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly SessionPair pair = new();
        private readonly PooledPluginMeters? owned;
        private readonly Task started;

        public Rig(PooledPluginMeters? shared = null)
        {
            owned = shared is null ? new PooledPluginMeters(new Plugins.RecordingLogger<PooledPluginMeters>()) : null;
            Meters = shared ?? owned!;
            ReplicaId = PoolReplicaId.New();
            Meters.Register(pair.A, ReplicaId);
            Mirror = Meters.MirrorOf(ReplicaId)!;
            started = pair.StartAsync().WaitAsync(Guard);
        }

        public PooledPluginMeters Meters { get; }

        public PoolReplicaId ReplicaId { get; }

        public MirroredMeters Mirror { get; }

        public MirrorRecorder Record() => new(Mirror);

        public async Task ReportAsync(MetricsReport report)
        {
            await started;
            await pair.B.CallAsync(MetricsTargets.Report, report, PoolPluginJson.Default.MetricsReport, PoolProtocolJson.Default.PoolEmpty, null, null, CancellationToken.None).WaitAsync(Guard);
        }

        public async Task EndAsync()
        {
            await started;
            await pair.StopAAsync().WaitAsync(Guard);
        }

        public async ValueTask DisposeAsync()
        {
            await started;
            await pair.DisposeAsync().AsTask().WaitAsync(Guard);
            owned?.Dispose();
        }
    }

    private sealed class MirrorRecorder : IDisposable
    {
        private readonly object gate = new();
        private readonly MeterListener listener = new();
        private readonly List<Instrument> published = [];
        private readonly List<Measured> measurements = [];
        private readonly List<(int Count, TaskCompletionSource Signal)> waiters = [];
        private int completed;

        public MirrorRecorder(object scope)
        {
            listener.InstrumentPublished = (instrument, subscriber) =>
            {
                if (!ReferenceEquals(instrument.Meter.Scope, scope))
                {
                    return;
                }

                lock (gate)
                {
                    published.Add(instrument);
                }

                subscriber.EnableMeasurementEvents(instrument);
            };
            listener.MeasurementsCompleted = (_, _) =>
            {
                lock (gate)
                {
                    completed++;
                    foreach (var waiter in waiters.Where(waiter => completed >= waiter.Count))
                    {
                        waiter.Signal.TrySetResult();
                    }
                }
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
            listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
            listener.Start();
        }

        public IReadOnlyList<Instrument> Published
        {
            get
            {
                lock (gate)
                {
                    return [.. published];
                }
            }
        }

        public IReadOnlyList<Measured> Measurements
        {
            get
            {
                lock (gate)
                {
                    return [.. measurements];
                }
            }
        }

        public int CompletedCount
        {
            get
            {
                lock (gate)
                {
                    return completed;
                }
            }
        }

        public void Poll() => listener.RecordObservableInstruments();

        public IReadOnlyList<Measured> TakeMeasurements()
        {
            lock (gate)
            {
                var taken = measurements.ToList();
                measurements.Clear();
                return taken;
            }
        }

        public Task CompletedAsync(int count)
        {
            lock (gate)
            {
                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (completed >= count)
                {
                    signal.SetResult();
                }
                else
                {
                    waiters.Add((count, signal));
                }

                return signal.Task;
            }
        }

        public void Dispose() => listener.Dispose();

        private void Record<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
            where T : struct
        {
            var recorded = new Measured(instrument.Name, Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture), tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value));
            lock (gate)
            {
                measurements.Add(recorded);
            }
        }
    }

    private sealed record Measured(string Instrument, double Value, Dictionary<string, object?> Tags);
}
