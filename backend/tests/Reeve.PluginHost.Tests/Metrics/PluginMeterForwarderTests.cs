using System.Diagnostics.Metrics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Metrics;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Facade;
using Reeve.PluginHost.Protocol.Tests;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Metrics;

[Collection(PluginMetersCollection.Name)]
public sealed class PluginMeterForwarderTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    public static TheoryData<MetricInstrumentKind> Kinds() => new(Enum.GetValues<MetricInstrumentKind>());

    [Fact]
    public async Task A_counter_is_reported_as_the_sum_per_tag_set()
    {
        await using var rig = new Rig();
        var meter = rig.Meter("1.2.3", [new("site", "attic")]);
        var counter = meter.CreateCounter<long>("demo.requests", "{request}", "Requests served", [new("scope", "all")]);

        counter.Add(1, new KeyValuePair<string, object?>("outcome", "ok"));
        counter.Add(1, new KeyValuePair<string, object?>("outcome", "ok"));
        counter.Add(1, new KeyValuePair<string, object?>("outcome", "ok"));
        counter.Add(2, new KeyValuePair<string, object?>("outcome", "fail"));
        var part = (await rig.TickAsync()).Of(meter);

        var declared = part.Meter!;
        declared.Version.Should().Be("1.2.3");
        declared.Tags.Select(tag => (tag.Key, tag.Value.GetString())).Should().Equal(("site", "attic"));
        var instrument = part.Instruments.Single();
        instrument.Name.Should().Be("demo.requests");
        instrument.Kind.Should().Be(MetricInstrumentKind.Counter);
        instrument.Integral.Should().BeTrue();
        instrument.Unit.Should().Be("{request}");
        instrument.Description.Should().Be("Requests served");
        instrument.Tags.Select(tag => (tag.Key, tag.Value.GetString())).Should().Equal(("scope", "all"));
        part.Points.Select(point => (point.Tags.Single().Value.GetString()!, point.Value))
            .Should().BeEquivalentTo([("ok", 3d), ("fail", 2d)]);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Each_instrument_kind_is_declared_with_its_kind(MetricInstrumentKind kind)
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var keep = new List<object>();
        switch (kind)
        {
            case MetricInstrumentKind.Counter:
                meter.CreateCounter<int>("i").Add(5);
                break;
            case MetricInstrumentKind.UpDownCounter:
                meter.CreateUpDownCounter<int>("i").Add(5);
                break;
            case MetricInstrumentKind.Histogram:
                meter.CreateHistogram<int>("i").Record(5);
                break;
            case MetricInstrumentKind.Gauge:
                meter.CreateGauge<int>("i").Record(5);
                break;
            case MetricInstrumentKind.ObservableCounter:
                keep.Add(meter.CreateObservableCounter("i", () => 5));
                break;
            case MetricInstrumentKind.ObservableUpDownCounter:
                keep.Add(meter.CreateObservableUpDownCounter("i", () => 5));
                break;
            default:
                keep.Add(meter.CreateObservableGauge("i", () => 5));
                break;
        }

        var part = (await rig.TickAsync()).Of(meter);

        part.Instruments.Single().Kind.Should().Be(kind);
        (part.Points.Count + part.Observations.Sum(observation => observation.Samples.Count)).Should().Be(1);
        GC.KeepAlive(keep);
    }

    [Theory]
    [InlineData("byte", true)]
    [InlineData("short", true)]
    [InlineData("int", true)]
    [InlineData("long", true)]
    [InlineData("float", false)]
    [InlineData("double", false)]
    [InlineData("decimal", false)]
    public async Task Every_numeric_type_is_heard(string type, bool integral)
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        switch (type)
        {
            case "byte":
                Count<byte>(meter);
                break;
            case "short":
                Count<short>(meter);
                break;
            case "int":
                Count<int>(meter);
                break;
            case "long":
                Count<long>(meter);
                break;
            case "float":
                Count<float>(meter);
                break;
            case "double":
                Count<double>(meter);
                break;
            default:
                Count<decimal>(meter);
                break;
        }

        var part = (await rig.TickAsync()).Of(meter);

        part.Instruments.Single().Integral.Should().Be(integral);
        part.Points.Single().Value.Should().Be(3);
    }

    [Fact]
    public async Task A_histogram_reports_every_value_and_its_bucket_boundaries()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var histogram = meter.CreateHistogram<double>("latency", advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [1, 2, 5] });

        histogram.Record(1.5);
        histogram.Record(2.5);
        var part = (await rig.TickAsync()).Of(meter);

        part.Points.Select(point => point.Value).Should().BeEquivalentTo([1.5, 2.5]);
        part.Instruments.Single().BucketBoundaries.Should().Equal(1, 2, 5);
    }

    [Fact]
    public async Task A_gauge_reports_its_last_value_per_tag_set()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var gauge = meter.CreateGauge<int>("level");

        gauge.Record(1, new KeyValuePair<string, object?>("room", "a"));
        gauge.Record(5, new KeyValuePair<string, object?>("room", "a"));
        gauge.Record(9, new KeyValuePair<string, object?>("room", "b"));
        var part = (await rig.TickAsync()).Of(meter);

        part.Points.Select(point => (point.Tags.Single().Value.GetString()!, point.Value))
            .Should().BeEquivalentTo([("a", 5d), ("b", 9d)]);
    }

    [Fact]
    public async Task An_observable_gauge_is_polled_at_each_flush()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        IEnumerable<Measurement<int>> samples = [new Measurement<int>(4, new KeyValuePair<string, object?>("room", "a")), new Measurement<int>(6, new KeyValuePair<string, object?>("room", "b"))];
        var gauge = meter.CreateObservableGauge("level", () => Volatile.Read(ref samples));

        var first = (await rig.TickAsync()).Of(meter);
        Volatile.Write(ref samples, []);
        var second = rig.Part(await rig.TickAsync(2), meter);

        first.Observations.Single().Samples.Select(sample => (sample.Tags.Single().Value.GetString()!, sample.Value))
            .Should().BeEquivalentTo([("a", 4d), ("b", 6d)]);
        second.Observations.Single().Samples.Should().BeEmpty();
        GC.KeepAlive(gauge);
    }

    [Fact]
    public async Task A_meter_outside_the_plugin_namespace_is_not_reported()
    {
        await using var rig = new Rig();
        using var foreign = new Meter("Other.Namespace." + Guid.NewGuid().ToString("N"));
        var foreignCounter = foreign.CreateCounter<int>("c");
        var meter = rig.Meter();
        meter.CreateCounter<int>("c").Add(1);

        foreignCounter.Add(1);
        var report = await rig.TickAsync();

        foreignCounter.Enabled.Should().BeFalse();
        report.Meters.Should().NotContain(declared => declared.Name == foreign.Name);
        report.Of(meter).Points.Should().ContainSingle();
    }

    [Fact]
    public async Task Nothing_is_sent_while_nothing_was_recorded()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var counter = meter.CreateCounter<int>("c");
        using var polled = new SemaphoreSlim(0);
        var gauge = meter.CreateObservableGauge<int>(
            "poll",
            () =>
            {
                polled.Release();
                return [];
            });

        await rig.AdvanceAsync();
        await polled.WaitAsync(HangGuard);
        await rig.AdvanceAsync();
        await polled.WaitAsync(HangGuard);
        await rig.AdvanceAsync();
        await polled.WaitAsync(HangGuard);
        counter.Add(1);
        await rig.AdvanceAsync();
        var report = await rig.ReportAsync(1);

        report.Of(meter).Points.Should().ContainSingle();
        GC.KeepAlive(gauge);
    }

    [Theory]
    [InlineData("float")]
    [InlineData("object")]
    public async Task A_measurement_on_an_existing_series_allocates_nothing(string kind)
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var counter = meter.CreateCounter<int>("c");
        object value = kind == "float" ? 0.1f : new FreshText();
        var tag = new KeyValuePair<string, object?>("k", value);
        for (var warmup = 0; warmup < 1000; warmup++)
        {
            counter.Add(1, tag);
        }

        ThreadAllocations.During(1000, () => counter.Add(1, tag)).Should().Be(0);
    }

    [Fact]
    public async Task A_tag_value_is_sent_by_its_kind()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();

        meter.CreateCounter<int>("c").Add(
            1,
            new KeyValuePair<string, object?>("text", "kitchen"),
            new KeyValuePair<string, object?>("flag", true),
            new KeyValuePair<string, object?>("whole", 42),
            new KeyValuePair<string, object?>("number", 1.5),
            new KeyValuePair<string, object?>("nothing", null),
            new KeyValuePair<string, object?>("address", new Uri("http://example.test/a")));
        var tags = (await rig.TickAsync()).Of(meter).Points.Single().Tags.ToDictionary(tag => tag.Key, tag => tag.Value);

        tags["text"].ValueKind.Should().Be(JsonValueKind.String);
        tags["text"].GetString().Should().Be("kitchen");
        tags["flag"].ValueKind.Should().Be(JsonValueKind.True);
        tags["whole"].ValueKind.Should().Be(JsonValueKind.Number);
        tags["whole"].GetInt64().Should().Be(42);
        tags["number"].ValueKind.Should().Be(JsonValueKind.Number);
        tags["number"].GetDouble().Should().Be(1.5);
        tags["nothing"].ValueKind.Should().Be(JsonValueKind.Null);
        tags["address"].ValueKind.Should().Be(JsonValueKind.String);
        tags["address"].GetString().Should().Be("http://example.test/a");
    }

    [Fact]
    public async Task A_disposed_meter_is_reported_as_completed_with_its_last_values()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var counter = meter.CreateCounter<int>("c");

        counter.Add(4);
        meter.Dispose();
        var part = (await rig.TickAsync()).Of(meter);

        var instrument = part.Instruments.Single();
        part.Points.Single().Value.Should().Be(4);
        part.Completed.Should().Equal(instrument.InstrumentId);
    }

    [Fact]
    public async Task An_instrument_that_never_recorded_anything_is_not_reported_as_completed()
    {
        await using var rig = new Rig();
        var silent = rig.Meter();
        silent.CreateCounter<int>("never");
        var other = rig.Meter();
        var counter = other.CreateCounter<int>("c");

        silent.Dispose();
        counter.Add(1);
        var report = await rig.TickAsync();

        report.Completed.Should().BeEmpty();
        report.Meters.Should().NotContain(declared => declared.Name == silent.Name);
        report.Of(other).Points.Should().ContainSingle();
    }

    [Fact]
    public async Task A_completion_follows_a_declaration_that_failed_in_the_same_report()
    {
        await using var rig = new Rig();
        var calls = 0;
        rig.Caller.Script(
            MetricsTargets.Report,
            _ => Interlocked.Increment(ref calls) == 1 ? throw new PoolCallException(PoolCallCodes.Busy, "busy") : new PoolEmpty());
        var meter = rig.Meter();
        var counter = meter.CreateCounter<int>("c");

        counter.Add(1);
        await rig.TickAsync();
        meter.Dispose();
        var part = (await rig.TickAsync(2)).Of(meter);

        part.Meter.Should().NotBeNull();
        part.Completed.Should().Equal(part.Instruments.Single().InstrumentId);
    }

    [Fact]
    public async Task A_completed_instrument_is_reported_once_and_the_other_meter_of_one_name_keeps_flowing()
    {
        await using var rig = new Rig();
        var name = "Reeve.Plugins.Test." + Guid.NewGuid().ToString("N");
        using var first = new Meter(name, null, [new KeyValuePair<string, object?>("instance", "one")]);
        using var second = new Meter(name, null, [new KeyValuePair<string, object?>("instance", "two")]);
        var firstCounter = first.CreateCounter<int>("c");
        var secondCounter = second.CreateCounter<int>("c");

        firstCounter.Add(1);
        secondCounter.Add(1);
        var one = await rig.TickAsync();
        first.Dispose();
        secondCounter.Add(1);
        var two = await rig.TickAsync(2);

        one.Meters.Where(declared => declared.Name == name).Should().HaveCount(2);
        var survivor = one.Meters.Single(declared => declared.Name == name && declared.Tags.Single().Value.GetString() == "two");
        two.Meters.Where(declared => declared.Name == name).Should().BeEmpty();
        two.Completed.Should().HaveCount(1);
        two.Points.Should().ContainSingle(point => point.Value == 1 && point.InstrumentId == one.Instruments.Single(instrument => instrument.MeterId == survivor.MeterId).InstrumentId);
    }

    [Fact]
    public async Task A_report_that_fails_is_counted_and_its_declarations_are_sent_again()
    {
        await using var rig = new Rig();
        var calls = 0;
        rig.Caller.Script(
            MetricsTargets.Report,
            _ => Interlocked.Increment(ref calls) == 1 ? throw new PoolCallException(PoolCallCodes.Busy, "busy") : new PoolEmpty());
        var meter = rig.Meter();
        var counter = meter.CreateCounter<int>("c");

        counter.Add(1, new KeyValuePair<string, object?>("k", "a"));
        counter.Add(1, new KeyValuePair<string, object?>("k", "b"));
        var first = await rig.TickAsync();
        var second = await rig.TickAsync(2);

        first.Of(meter).Points.Should().HaveCount(2);
        var again = second.Of(meter);
        again.Meter.Should().NotBeNull();
        again.Instruments.Should().ContainSingle();
        second.Dropped.Should().Be(2);
    }

    [Fact]
    public async Task Only_one_report_is_in_flight()
    {
        await using var rig = new Rig(answer: false);
        var released = false;
        var secondStartedAfterRelease = false;
        var calls = 0;
        rig.Caller.Script(
            MetricsTargets.Report,
            _ =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    secondStartedAfterRelease = Volatile.Read(ref released);
                }

                return null;
            });
        var meter = rig.Meter();
        var counter = meter.CreateCounter<int>("c");

        counter.Add(1);
        await rig.AdvanceAsync();
        var first = await rig.Caller.WaitForCallAsync(MetricsTargets.Report);
        counter.Add(5);
        await rig.AdvanceAsync();
        await rig.AdvanceAsync();
        Volatile.Write(ref released, true);
        first.Answer(new PoolEmpty());
        var second = await rig.Caller.WaitForCallAsync(MetricsTargets.Report, 2);
        second.Answer(new PoolEmpty());

        secondStartedAfterRelease.Should().BeTrue();
        rig.Part(second.RequestAs<MetricsReport>(), meter).Points.Single().Value.Should().Be(5);
    }

    [Fact]
    public async Task An_observable_callback_that_throws_does_not_stop_the_others()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var broken = meter.CreateObservableGauge("broken", new Func<int>(() => throw new InvalidOperationException("broken")));
        var working = meter.CreateObservableGauge("working", () => 7);

        var part = (await rig.TickAsync()).Of(meter);

        part.Observations.Should().Contain(observation => observation.Samples.Count == 1 && observation.Samples[0].Value == 7);
        await rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("1 observable instrument callbacks failed", StringComparison.Ordinal));
        GC.KeepAlive(broken);
        GC.KeepAlive(working);
    }

    [Fact]
    public async Task An_observable_callback_that_keeps_failing_is_logged_once()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var broken = meter.CreateObservableGauge("broken", new Func<int>(() => throw new InvalidOperationException("broken")));
        var working = meter.CreateObservableGauge("working", () => 7);

        await rig.TickAsync();
        await rig.TickAsync(2);
        await rig.TickAsync(3);

        rig.Logs.Entries.Where(IsObservableFailure).Should().ContainSingle()
            .Which.Level.Should().Be(LogLevel.Warning);
        GC.KeepAlive(broken);
        GC.KeepAlive(working);
    }

    [Fact]
    public async Task A_change_in_the_number_of_failing_callbacks_is_logged()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var secondFails = false;
        var first = meter.CreateObservableGauge("first", new Func<int>(() => throw new InvalidOperationException("first")));
        var second = meter.CreateObservableGauge("second", new Func<int>(() => Volatile.Read(ref secondFails) ? throw new InvalidOperationException("second") : 1));
        var working = meter.CreateObservableGauge("working", () => 7);

        await rig.TickAsync();
        Volatile.Write(ref secondFails, true);
        await rig.TickAsync(2);
        await rig.TickAsync(3);

        var failures = rig.Logs.Entries.Where(IsObservableFailure).ToList();
        failures.Should().HaveCount(2).And.OnlyContain(entry => entry.Level == LogLevel.Warning);
        failures[0].Message.Should().StartWith("1 observable");
        failures[1].Message.Should().StartWith("2 observable");
        GC.KeepAlive(first);
        GC.KeepAlive(second);
        GC.KeepAlive(working);
    }

    [Fact]
    public async Task The_first_round_without_a_failure_is_logged_once()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var failing = true;
        var flaky = meter.CreateObservableGauge("flaky", new Func<int>(() => Volatile.Read(ref failing) ? throw new InvalidOperationException("flaky") : 1));
        var working = meter.CreateObservableGauge("working", () => 7);

        await rig.TickAsync();
        await rig.TickAsync(2);
        Volatile.Write(ref failing, false);
        await rig.TickAsync(3);
        await rig.TickAsync(4);

        var logged = rig.Logs.Entries.Where(IsObservableEntry).ToList();
        logged.Should().HaveCount(2);
        logged[0].Level.Should().Be(LogLevel.Warning);
        logged[1].Level.Should().Be(LogLevel.Information);
        logged[1].Message.Should().Contain("2 rounds");
        logged[1].Exception.Should().BeNull();
        GC.KeepAlive(flaky);
        GC.KeepAlive(working);
    }

    [Fact]
    public async Task A_forwarder_whose_callbacks_never_fail_logs_nothing()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var working = meter.CreateObservableGauge("working", () => 7);

        await rig.TickAsync();
        await rig.TickAsync(2);
        await rig.TickAsync(3);

        rig.Logs.Entries.Where(IsObservableEntry).Should().BeEmpty();
        GC.KeepAlive(working);
    }

    [Fact]
    public async Task A_failure_after_a_recovery_is_logged_again()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var failing = true;
        var flaky = meter.CreateObservableGauge("flaky", new Func<int>(() => Volatile.Read(ref failing) ? throw new InvalidOperationException("flaky") : 1));
        var working = meter.CreateObservableGauge("working", () => 7);

        await rig.TickAsync();
        Volatile.Write(ref failing, false);
        await rig.TickAsync(2);
        Volatile.Write(ref failing, true);
        await rig.TickAsync(3);

        var logged = rig.Logs.Entries.Where(IsObservableEntry).ToList();
        logged.Select(entry => entry.Level).Should().Equal(LogLevel.Warning, LogLevel.Information, LogLevel.Warning);
        logged[1].Message.Should().Contain("after 1 round with failures");
        GC.KeepAlive(flaky);
        GC.KeepAlive(working);
    }

    [Fact]
    public async Task An_instrument_beyond_the_limit_is_not_collected_and_a_warning_names_it()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var counters = Enumerable.Range(0, MetricsWireLimits.MaxInstruments).Select(number => meter.CreateCounter<int>("c" + number.ToString(CultureInfo.InvariantCulture))).ToList();

        var beyond = meter.CreateCounter<int>("one-too-many");

        counters.Should().OnlyContain(counter => counter.Enabled);
        beyond.Enabled.Should().BeFalse();
        await rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("one-too-many", StringComparison.Ordinal)
            && entry.Message.Contains(meter.Name, StringComparison.Ordinal)
            && entry.Message.Contains(MetricsWireLimits.MaxInstruments.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_instrument_name_beyond_the_limit_is_not_collected_and_a_warning_names_it()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var name = new string('n', MetricsWireLimits.MaxNameLength + 1);

        var counter = meter.CreateCounter<int>(name);

        counter.Enabled.Should().BeFalse();
        await rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains(name, StringComparison.Ordinal)
            && entry.Message.Contains(meter.Name, StringComparison.Ordinal)
            && entry.Message.Contains(MetricsWireLimits.MaxNameLength.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_integral_histogram_with_a_boundary_beyond_2_to_the_53_is_not_collected_and_a_warning_names_it()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();

        var beyond = meter.CreateHistogram<long>("wide", advice: new InstrumentAdvice<long> { HistogramBucketBoundaries = [1, MetricsWireLimits.MaxExactInteger + 1] });
        var within = meter.CreateHistogram<long>("narrow", advice: new InstrumentAdvice<long> { HistogramBucketBoundaries = [1, MetricsWireLimits.MaxExactInteger] });

        beyond.Enabled.Should().BeFalse();
        within.Enabled.Should().BeTrue();
        await rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("wide", StringComparison.Ordinal)
            && entry.Message.Contains(meter.Name, StringComparison.Ordinal)
            && entry.Message.Contains(MetricsWireLimits.MaxExactInteger.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_histogram_whose_boundaries_meet_when_converted_to_double_is_not_collected_and_a_warning_names_it()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();

        var close = meter.CreateHistogram<decimal>("close", advice: new InstrumentAdvice<decimal> { HistogramBucketBoundaries = [1.00000000000000000001m, 1.00000000000000000002m] });

        close.Enabled.Should().BeFalse();
        await rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("close", StringComparison.Ordinal)
            && entry.Message.Contains(meter.Name, StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_integral_value_beyond_2_to_the_53_is_dropped_and_counted()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var counter = meter.CreateCounter<long>("c");
        var gauge = meter.CreateGauge<long>("g");

        counter.Add(MetricsWireLimits.MaxExactInteger + 1);
        counter.Add(3);
        gauge.Record(-MetricsWireLimits.MaxExactInteger - 1);
        gauge.Record(7);
        var report = await rig.TickAsync();

        report.Of(meter).Points.Select(point => point.Value).Should().BeEquivalentTo([3d, 7d]);
        report.Dropped.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sum_that_a_measurement_would_push_beyond_2_to_the_53_drops_that_measurement(bool negative)
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var sign = negative ? -1 : 1;
        var counter = meter.CreateUpDownCounter<long>("c");
        var fractional = meter.CreateUpDownCounter<double>("f");

        counter.Add(sign * (MetricsWireLimits.MaxExactInteger - 1));
        counter.Add(sign * 2);
        counter.Add(sign * 1);
        fractional.Add(sign * 9e15);
        fractional.Add(sign * 9e15);
        var report = await rig.TickAsync();

        var points = report.Of(meter).Points;
        points.Should().Contain(point => point.Value == sign * MetricsWireLimits.MaxExactInteger);
        points.Should().Contain(point => point.Value == sign * 1.8e16);
        points.Should().HaveCount(2);
        report.Dropped.Should().Be(1);
    }

    [Fact]
    public async Task A_negative_counter_delta_is_dropped_and_counted_and_the_sibling_points_arrive()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var whole = meter.CreateCounter<int>("whole");
        var fractional = meter.CreateCounter<double>("fractional");
        var upDown = meter.CreateUpDownCounter<int>("updown");

        whole.Add(-1, new KeyValuePair<string, object?>("fresh", "yes"));
        whole.Add(5);
        whole.Add(-2);
        fractional.Add(1.5);
        fractional.Add(-0.5);
        upDown.Add(-3);
        var report = await rig.TickAsync();

        var points = report.Of(meter).Points;
        var named = report.Of(meter).Instruments.ToDictionary(instrument => instrument.Name, instrument => instrument.InstrumentId);
        points.Where(point => point.InstrumentId == named["whole"]).Select(point => point.Value).Should().Equal(5d);
        points.Where(point => point.InstrumentId == named["fractional"]).Select(point => point.Value).Should().Equal(1.5);
        points.Where(point => point.InstrumentId == named["updown"]).Select(point => point.Value).Should().Equal(-3d);
        report.Dropped.Should().Be(3);
    }

    [Fact]
    public async Task Completions_are_reported_before_the_declarations_of_a_flush_that_is_split()
    {
        const int Old = 10;
        const int New = 200;
        await using var rig = new Rig();
        var old = rig.Meter();
        foreach (var number in Enumerable.Range(0, Old))
        {
            old.CreateCounter<int>("old" + number.ToString(CultureInfo.InvariantCulture)).Add(1);
        }

        var first = await rig.TickAsync();
        old.Dispose();
        var fresh = rig.Meter();
        var description = new string('d', MetricsWireLimits.MaxDescriptionLength);
        foreach (var number in Enumerable.Range(0, New))
        {
            fresh.CreateCounter<int>("new" + number.ToString(CultureInfo.InvariantCulture), null, description).Add(1);
        }

        var reports = await rig.TickUntilAsync(all => all.Sum(report => report.Points.Count) >= Old + New);

        var oldIds = first.Of(old).Instruments.Select(instrument => instrument.InstrumentId).ToList();
        reports.Should().HaveCountGreaterThan(2);
        reports[1].Completed.Should().BeEquivalentTo(oldIds);
    }

    [Fact]
    public void A_meter_whose_declared_instruments_all_completed_is_declared_again_with_the_next_instrument()
    {
        var builder = new MeterReportBuilder();
        using var meter = new Meter("Reeve.Plugins.Test." + Guid.NewGuid().ToString("N"));
        var declared = meter.CreateCounter<int>("declared");
        var late = meter.CreateCounter<int>("late");
        var declaredState = builder.Admit(declared).State!;
        var lateState = builder.Admit(late).State!;

        builder.Record(declaredState, 1, default);
        var flush = builder.Take();
        MeterFlush.Answered(flush.NextReport()!);
        builder.Complete(declaredState);
        flush = builder.Take();
        MeterFlush.Answered(flush.NextReport()!);
        builder.Record(lateState, 1, default);
        builder.Complete(lateState);
        var report = builder.Take().NextReport()!.Wire;

        report.Meters.Should().ContainSingle(announced => announced.Name == meter.Name);
        report.Instruments.Should().ContainSingle(announced => announced.Name == "late");
    }

    [Fact]
    public void A_meter_disposed_by_a_report_that_failed_after_the_backend_applied_it_is_declared_again_with_its_next_report()
    {
        var builder = new MeterReportBuilder();
        using var meter = new Meter("Reeve.Plugins.Test." + Guid.NewGuid().ToString("N"));
        var first = meter.CreateCounter<int>("first");
        var second = meter.CreateCounter<int>("second");
        var firstState = builder.Admit(first).State!;
        builder.Record(firstState, 1, default);
        var warmup = builder.Take();
        MeterFlush.Answered(warmup.NextReport()!);
        var secondState = builder.Admit(second).State!;
        builder.Record(secondState, 1, default);
        builder.Complete(firstState);
        builder.Complete(secondState);

        var flush = builder.Take();
        var failing = flush.NextReport()!;
        flush.Failed(failing);
        var retry = builder.Take().NextReport()!;

        failing.Wire.Instruments.Should().ContainSingle(announced => announced.Name == "second");
        failing.Wire.Completed.Should().HaveCount(2);
        retry.Wire.Meters.Should().ContainSingle(announced => announced.Name == meter.Name);
        retry.Wire.Instruments.Should().ContainSingle(announced => announced.Name == "second");
    }

    [Fact]
    public void Every_report_that_declares_an_instrument_declares_its_meter_whatever_earlier_reports_declared()
    {
        var builder = new MeterReportBuilder();
        using var meter = new Meter("Reeve.Plugins.Test." + Guid.NewGuid().ToString("N"));
        var first = builder.Admit(meter.CreateCounter<int>("first")).State!;
        var second = builder.Admit(meter.CreateCounter<int>("second")).State!;
        builder.Record(first, 1, default);
        var flush = builder.Take();
        MeterFlush.Answered(flush.NextReport()!);
        builder.Record(first, 1, default);
        builder.Record(second, 1, default);

        var report = builder.Take().NextReport()!.Wire;

        report.Instruments.Should().ContainSingle(announced => announced.Name == "second");
        report.Meters.Should().ContainSingle(announced => announced.Name == meter.Name);
        report.Points.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("instrument")]
    [InlineData("meter")]
    public void An_instrument_tagged_with_the_reserved_process_key_is_refused_and_a_sibling_is_still_reported(string carrier)
    {
        var builder = new MeterReportBuilder();
        var reserved = new KeyValuePair<string, object?>(MetricsWireLimits.ReservedTagKey, "x");
        using var meter = new Meter("Reeve.Plugins.Test." + Guid.NewGuid().ToString("N"), null, carrier == "meter" ? [reserved] : null);
        using var other = new Meter("Reeve.Plugins.Test." + Guid.NewGuid().ToString("N"));

        var refused = builder.Admit(meter.CreateCounter<int>("tagged", null, null, carrier == "instrument" ? [reserved] : []));
        var sibling = builder.Admit(other.CreateCounter<int>("sibling"));
        builder.Record(sibling.State!, 1, default);
        var report = builder.Take().NextReport()!.Wire;

        refused.State.Should().BeNull();
        refused.Refusal.Should().Contain(MetricsWireLimits.ReservedTagKey);
        report.Instruments.Should().ContainSingle(announced => announced.Name == "sibling");
        report.Points.Should().ContainSingle();
    }

    [Fact]
    public void When_the_meter_identifiers_run_out_the_instruments_of_held_meters_are_still_collected()
    {
        var builder = new MeterReportBuilder(int.MaxValue - 1, 0);
        using var held = new Meter("Reeve.Plugins.Test." + Guid.NewGuid().ToString("N"));
        using var beyond = new Meter("Reeve.Plugins.Test." + Guid.NewGuid().ToString("N"));

        var heldFirst = builder.Admit(held.CreateCounter<int>("first"));
        var refused = builder.Admit(beyond.CreateCounter<int>("other"));
        var heldSecond = builder.Admit(held.CreateCounter<int>("second"));

        heldFirst.State.Should().NotBeNull();
        heldSecond.State.Should().NotBeNull();
        refused.State.Should().BeNull();
        refused.Refusal.Should().Contain("meter identifier");
    }

    [Fact]
    public async Task When_the_identifiers_run_out_new_instruments_are_not_collected_and_the_sibling_arrives()
    {
        await using var rig = new Rig(new MeterReportBuilder(int.MaxValue - 1, int.MaxValue - 1));
        var meter = rig.Meter();
        var kept = meter.CreateCounter<int>("kept");
        var beyond = meter.CreateCounter<int>("beyond");
        var otherMeter = rig.Meter();
        var other = otherMeter.CreateCounter<int>("other");

        kept.Add(1);
        beyond.Add(1);
        other.Add(1);
        var report = await rig.TickAsync();

        beyond.Enabled.Should().BeFalse();
        other.Enabled.Should().BeFalse();
        report.Of(meter).Instruments.Single().InstrumentId.Should().Be(int.MaxValue);
        report.Of(meter).Points.Should().ContainSingle();
        await rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("beyond", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_observable_gauge_whose_first_report_failed_after_the_deadline_is_cleared_when_it_goes_quiet()
    {
        await using var rig = new Rig();
        var calls = 0;
        rig.Caller.Script(
            MetricsTargets.Report,
            _ => Interlocked.Increment(ref calls) == 1 ? throw new PoolCallException(PoolCallCodes.DeadlineExceeded, "late") : new PoolEmpty());
        var meter = rig.Meter();
        IEnumerable<Measurement<int>> samples = [new Measurement<int>(4, new KeyValuePair<string, object?>("room", "a"))];
        var gauge = meter.CreateObservableGauge("level", () => Volatile.Read(ref samples));

        var first = (await rig.TickAsync()).Of(meter);
        Volatile.Write(ref samples, []);
        var second = rig.Part(await rig.TickAsync(2), meter);

        first.Observations.Single().Samples.Should().ContainSingle();
        second.Observations.Single().Samples.Should().BeEmpty();
        GC.KeepAlive(gauge);
    }

    [Theory]
    [InlineData("tags")]
    [InlineData("key")]
    [InlineData("reserved")]
    [InlineData("value")]
    [InlineData("nan")]
    [InlineData("series")]
    [InlineData("histogram")]
    public async Task A_measurement_outside_the_limits_is_dropped_and_counted(string breach)
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var counter = meter.CreateCounter<double>("c");
        var histogram = meter.CreateHistogram<double>("h");
        var expectedPoints = 1;

        counter.Add(1, new KeyValuePair<string, object?>("k", "ok"));
        switch (breach)
        {
            case "tags":
                counter.Add(1, Enumerable.Range(0, MetricsWireLimits.MaxTagsPerSet + 1).Select(number => new KeyValuePair<string, object?>("k" + number.ToString(CultureInfo.InvariantCulture), "v")).ToArray());
                break;
            case "key":
                counter.Add(1, new KeyValuePair<string, object?>(new string('k', MetricsWireLimits.MaxTagKeyLength + 1), "v"));
                break;
            case "reserved":
                counter.Add(1, new KeyValuePair<string, object?>(MetricsWireLimits.ReservedTagKey, "v"));
                break;
            case "value":
                counter.Add(1, new KeyValuePair<string, object?>("k", new string('v', MetricsWireLimits.MaxTagValueLength + 1)));
                break;
            case "nan":
                counter.Add(double.NaN);
                break;
            case "series":
                for (var number = 0; number < MetricsWireLimits.MaxSeriesPerInstrument; number++)
                {
                    counter.Add(1, new KeyValuePair<string, object?>("n", number));
                }

                expectedPoints = MetricsWireLimits.MaxSeriesPerInstrument;
                break;
            default:
                for (var number = 0; number < MetricsWireLimits.MaxHistogramValues + 1; number++)
                {
                    histogram.Record(number);
                }

                expectedPoints = 1 + MetricsWireLimits.MaxHistogramValues;
                break;
        }

        var reports = await rig.TickUntilAsync(all => all.Sum(report => rig.Part(report, meter).Points.Count) >= expectedPoints);

        reports.Sum(report => rig.Part(report, meter).Points.Count).Should().Be(expectedPoints);
        reports.Sum(report => report.Dropped).Should().Be(1);
    }

    [Fact]
    public async Task A_flush_larger_than_one_report_is_split_and_every_report_fits_a_frame()
    {
        const int Sets = 2000;
        var pair = new LoopbackPair();
        try
        {
            var received = new List<MetricsReport>();
            var points = 0;
            var allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sessionStillServing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pair.B.Handle(
                MetricsTargets.Report,
                PoolPluginJson.Default.MetricsReport,
                PoolProtocolJson.Default.PoolEmpty,
                (report, _, _) =>
                {
                    lock (received)
                    {
                        received.Add(report);
                        points += report.Points.Count;
                        if (points >= Sets)
                        {
                            allArrived.TrySetResult();
                        }

                        if (points > Sets)
                        {
                            sessionStillServing.TrySetResult();
                        }
                    }

                    return Task.FromResult(new PoolEmpty());
                });
            await pair.StartAsync();
            using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
            var time = new ObservedTimeProvider();
            var logs = new RecordingLoggerFactory();
            var forwarder = new PluginMeterForwarder(caller, new ScriptedReplicas(("backend-a", "1")), time, logs.CreateLogger("test"));
            try
            {
                forwarder.Start();
                var meter = new Meter("Reeve.Plugins.Test." + Guid.NewGuid().ToString("N"));
                var counter = meter.CreateCounter<int>("c");
                var keys = Enumerable.Range(0, MetricsWireLimits.MaxTagsPerSet)
                    .Select(number => number.ToString("D2", CultureInfo.InvariantCulture) + new string('ж', MetricsWireLimits.MaxTagKeyLength - 2))
                    .ToArray();
                for (var set = 0; set < Sets; set++)
                {
                    var value = set.ToString("D4", CultureInfo.InvariantCulture) + new string('é', MetricsWireLimits.MaxTagValueLength - 4);
                    counter.Add(1, keys.Select(key => new KeyValuePair<string, object?>(key, value)).ToArray());
                }

                await time.WhenTimerCreated(MetricsWireLimits.FlushInterval).WaitAsync(HangGuard);
                time.Advance(MetricsWireLimits.FlushInterval);
                await Task.WhenAny(allArrived.Task, forwarder.Stopped, logs.WaitForAsync(entry => entry.Level >= LogLevel.Warning)).WaitAsync(HangGuard);

                List<MetricsReport> reports;
                lock (received)
                {
                    reports = [.. received];
                }

                logs.Entries.Where(entry => entry.Level >= LogLevel.Warning).Should().BeEmpty();
                forwarder.Stopped.IsCompleted.Should().BeFalse();
                reports.Should().HaveCountGreaterThan(1);
                reports.Sum(report => report.Points.Count).Should().Be(Sets);
                reports.Sum(report => report.Dropped).Should().Be(0);
                reports.Select(report => JsonSerializer.SerializeToUtf8Bytes(report, PoolPluginJson.Default.MetricsReport).Length)
                    .Should().OnlyContain(length => length <= MetricsWireLimits.MaxReportBytes);
                counter.Add(1, new KeyValuePair<string, object?>(keys[0], "after"));
                time.Advance(MetricsWireLimits.FlushInterval);
                await sessionStillServing.Task.WaitAsync(HangGuard);
                meter.Dispose();
            }
            finally
            {
                await forwarder.DisposeAsync().AsTask().WaitAsync(HangGuard);
            }
        }
        finally
        {
            await pair.DisposeAsync().AsTask().WaitAsync(HangGuard);
        }
    }

    [Fact]
    public async Task A_report_that_cannot_reach_its_home_is_counted_dropped_and_the_loop_keeps_reporting()
    {
        await using var rig = new Rig();
        var attempts = 0;
        rig.Caller.Script(MetricsTargets.Report, _ => Interlocked.Increment(ref attempts) == 1
            ? throw new PoolCallException(PoolCallCodes.SessionEnded, "unreachable")
            : new PoolEmpty());
        var meter = rig.Meter();
        var counter = meter.CreateCounter<int>("c");
        counter.Add(1);

        await rig.TickAsync();
        counter.Add(1);
        var second = await rig.TickAsync(2);

        rig.Forwarder.Stopped.IsCompleted.Should().BeFalse();
        second.Dropped.Should().Be(1);
        second.Of(meter, rig.Caller.CallsTo(MetricsTargets.Report).Select(call => call.RequestAs<MetricsReport>()).ToList()).Points.Single().Value.Should().Be(1);
    }

    [Fact]
    public async Task Reports_go_to_the_replica_the_registry_names_as_home()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        meter.CreateCounter<int>("c").Add(1);

        await rig.TickAsync();

        rig.Caller.CallsTo(MetricsTargets.Report).Single().Options.Route.Should().Be(new PoolRoute.Replica("backend-a"));
    }

    [Fact]
    public async Task A_newer_replica_registering_does_not_move_the_home()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var counter = meter.CreateCounter<int>("c");
        counter.Add(1);
        await rig.TickAsync();

        rig.Replicas.Register(("backend-0", "1"), ("backend-a", "1"), ("backend-b", "1"));
        counter.Add(1);
        var second = await rig.TickAsync(2);

        rig.Caller.CallsTo(MetricsTargets.Report).Select(call => call.Options.Route).Should().OnlyContain(route => route == new PoolRoute.Replica("backend-a"));
        second.Instruments.Should().BeEmpty();
        second.Meters.Should().BeEmpty();
        second.Points.Single().Value.Should().Be(1);
    }

    [Fact]
    public async Task The_home_leaving_the_registry_moves_the_home_and_every_declaration_is_sent_again()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var counter = meter.CreateCounter<int>("c");
        var gauge = meter.CreateGauge<double>("g");
        counter.Add(1);
        gauge.Record(2);
        var first = await rig.TickAsync();

        rig.Replicas.Register(("backend-b", "1"));
        counter.Add(5);
        var second = await rig.TickAsync(2);

        var calls = rig.Caller.CallsTo(MetricsTargets.Report);
        calls[0].Options.Route.Should().Be(new PoolRoute.Replica("backend-a"));
        calls[1].Options.Route.Should().Be(new PoolRoute.Replica("backend-b"));
        second.Of(meter).Instruments.Select(instrument => instrument.InstrumentId)
            .Should().BeEquivalentTo(first.Of(meter).Instruments.Select(instrument => instrument.InstrumentId));
        second.Of(meter).Meter.Should().NotBeNull();
        second.Of(meter).Points.Select(point => point.Value).Should().Equal(5);
    }

    [Fact]
    public async Task A_restarted_home_with_a_new_incarnation_is_a_new_home()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        var counter = meter.CreateCounter<int>("c");
        counter.Add(1);
        await rig.TickAsync();

        rig.Replicas.Register(("backend-a", "2"));
        counter.Add(1);
        var second = await rig.TickAsync(2);

        second.Of(meter).Instruments.Should().ContainSingle();
        second.Of(meter).Meter.Should().NotBeNull();
    }

    [Fact]
    public async Task Without_a_live_replica_or_with_a_list_that_is_not_complete_nothing_is_sent_and_the_measurements_wait()
    {
        await using var rig = new Rig();
        var meter = rig.Meter();
        meter.CreateCounter<int>("c").Add(3);
        rig.Replicas.Register();
        await rig.AdvanceAsync();
        await rig.Replicas.LookedAtAsync(1);
        rig.Replicas.Complete = false;
        await rig.AdvanceAsync();
        await rig.Replicas.LookedAtAsync(2);

        rig.Replicas.Complete = true;
        rig.Replicas.Register(("backend-a", "1"));
        var report = await rig.TickAsync();

        rig.Caller.CallsTo(MetricsTargets.Report).Should().ContainSingle();
        report.Of(meter).Points.Single().Value.Should().Be(3);
        rig.Logs.Entries.Where(entry => entry.Level == LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task A_home_that_keeps_failing_is_logged_once_until_a_report_is_delivered_again()
    {
        await using var rig = new Rig();
        var failing = true;
        rig.Caller.Script(MetricsTargets.Report, _ => failing
            ? throw new PoolCallException(PoolCallCodes.SessionEnded, "unreachable")
            : new PoolEmpty());
        var meter = rig.Meter();
        var counter = meter.CreateCounter<int>("c");
        counter.Add(1);
        await rig.TickAsync();
        counter.Add(1);
        await rig.TickAsync(2);
        counter.Add(1);
        await rig.TickAsync(3);
        rig.Logs.Entries.Where(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("not delivered", StringComparison.Ordinal)).Should().ContainSingle();

        failing = false;
        counter.Add(1);
        await rig.TickAsync(4);
        await rig.AdvanceAsync();

        rig.Logs.Entries.Where(entry => entry.Message.Contains("delivered again", StringComparison.Ordinal)).Should().ContainSingle();
    }

    [Fact]
    public async Task Every_report_names_the_incarnation_of_the_process_that_sent_it()
    {
        await using var first = new Rig();
        await using var second = new Rig();
        var one = first.Meter();
        one.CreateCounter<int>("c").Add(1);
        var two = second.Meter();
        two.CreateCounter<int>("c").Add(1);

        var a = await first.TickAsync();
        var b = await second.TickAsync();
        first.Meter().CreateCounter<int>("d").Add(1);
        var again = await first.TickAsync(2);

        a.Incarnation.Should().NotBe(Guid.Empty).And.NotBe(b.Incarnation);
        again.Incarnation.Should().Be(a.Incarnation);
    }

    [Fact]
    public async Task Disposing_stops_listening()
    {
        var rig = new Rig();
        var meter = rig.Meter();
        var counter = meter.CreateCounter<int>("c");
        counter.Enabled.Should().BeTrue();

        await rig.DisposeAsync();

        counter.Enabled.Should().BeFalse();
        rig.Forwarder.Stopped.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task Disposing_while_a_report_is_in_flight_ends_the_forwarder_without_reporting_a_failure()
    {
        var rig = new Rig(answer: false);
        rig.Meter().CreateCounter<int>("c").Add(1);
        await rig.TickAsync();

        await rig.DisposeAsync();

        rig.Forwarder.Stopped.IsCompletedSuccessfully.Should().BeTrue();
        rig.Logs.Entries.Where(entry => entry.Level >= LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_that_is_disposed_ends_the_forwarder_without_reporting_a_failure()
    {
        await using var rig = new Rig();
        rig.Caller.Script(MetricsTargets.Report, _ => throw new ObjectDisposedException("session"));
        rig.Meter().CreateCounter<int>("c").Add(1);

        await rig.TickAsync();
        await rig.Forwarder.Stopped.WaitAsync(HangGuard);

        rig.Logs.Entries.Where(entry => entry.Level >= LogLevel.Warning).Should().BeEmpty();
    }

    private sealed class FreshText
    {
        public override string ToString() => new('x', 8);
    }

    private static void Count<T>(Meter meter)
        where T : struct, INumber<T>
    {
        var counter = meter.CreateCounter<T>("c");
        counter.Add(T.CreateTruncating(1));
        counter.Add(T.CreateTruncating(2));
    }

    private static bool IsObservableFailure(RecordingLoggerFactory.Entry entry) =>
        entry.Level == LogLevel.Warning && entry.Message.Contains("observable instrument callbacks failed", StringComparison.Ordinal);

    private static bool IsObservableEntry(RecordingLoggerFactory.Entry entry) =>
        entry.Message.Contains("observable instrument callbacks", StringComparison.Ordinal);

    private sealed class Rig : IAsyncDisposable
    {
        private readonly List<Meter> meters = [];

        public Rig(MeterReportBuilder? builder = null, bool answer = true, ScriptedReplicas? replicas = null)
        {
            Replicas = replicas ?? new ScriptedReplicas(("backend-a", "1"));
            Caller = new ScriptedPoolCaller();
            if (answer)
            {
                Caller.Script(MetricsTargets.Report, _ => new PoolEmpty());
            }

            Forwarder = new PluginMeterForwarder(Caller, Replicas, Time, Logs.CreateLogger("metrics"), builder);
            Forwarder.Start();
        }

        public ScriptedReplicas Replicas { get; }

        public ObservedTimeProvider Time { get; } = new();

        public ScriptedPoolCaller Caller { get; }

        public RecordingLoggerFactory Logs { get; } = new();

        public PluginMeterForwarder Forwarder { get; }

        public Meter Meter(string? version = null, IEnumerable<KeyValuePair<string, object?>>? tags = null)
        {
            var meter = new Meter("Reeve.Plugins.Test." + Guid.NewGuid().ToString("N"), version, tags);
            meters.Add(meter);
            return meter;
        }

        public ReportPart Part(MetricsReport report, Meter meter) =>
            report.Of(meter, Caller.CallsTo(MetricsTargets.Report).Select(call => call.RequestAs<MetricsReport>()).ToList());

        public async Task AdvanceAsync()
        {
            await Time.WhenTimerCreated(MetricsWireLimits.FlushInterval).WaitAsync(HangGuard);
            Time.Advance(MetricsWireLimits.FlushInterval);
        }

        public async Task<MetricsReport> TickAsync(int number = 1)
        {
            await AdvanceAsync();
            return await ReportAsync(number);
        }

        public async Task<MetricsReport> ReportAsync(int number) =>
            (await Caller.WaitForCallAsync(MetricsTargets.Report, number)).RequestAs<MetricsReport>();

        public async Task<IReadOnlyList<MetricsReport>> TickUntilAsync(Func<IReadOnlyList<MetricsReport>, bool> done)
        {
            await AdvanceAsync();
            var number = 1;
            while (true)
            {
                await ReportAsync(number);
                var reports = Caller.CallsTo(MetricsTargets.Report).Select(call => call.RequestAs<MetricsReport>()).ToList();
                if (done(reports))
                {
                    return reports;
                }

                number++;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Forwarder.DisposeAsync().AsTask().WaitAsync(HangGuard);
            foreach (var meter in meters)
            {
                meter.Dispose();
            }
        }
    }
}

internal static class MetricsReportExtensions
{
    public static ReportPart Of(this MetricsReport report, Meter meter) => report.Of(meter, [report]);

    public static ReportPart Of(this MetricsReport report, Meter meter, IReadOnlyList<MetricsReport> declaredIn)
    {
        var declared = declaredIn.SelectMany(candidate => candidate.Meters).Where(candidate => candidate.Name == meter.Name).ToList();
        var ids = declared.Select(candidate => candidate.MeterId).ToHashSet();
        var instruments = declaredIn.SelectMany(candidate => candidate.Instruments).Where(candidate => ids.Contains(candidate.MeterId)).DistinctBy(candidate => candidate.InstrumentId).ToList();
        var instrumentIds = instruments.Select(candidate => candidate.InstrumentId).ToHashSet();
        return new ReportPart(
            declared.FirstOrDefault(),
            instruments,
            report.Points.Where(point => instrumentIds.Contains(point.InstrumentId)).ToList(),
            report.Observations.Where(observation => instrumentIds.Contains(observation.InstrumentId)).ToList(),
            report.Completed.Where(instrumentIds.Contains).ToList());
    }
}

internal sealed record ReportPart(
    MetricMeter? Meter,
    IReadOnlyList<MetricInstrument> Instruments,
    IReadOnlyList<MetricPoint> Points,
    IReadOnlyList<MetricObservation> Observations,
    IReadOnlyList<int> Completed);
