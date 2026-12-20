using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Metrics;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;
using MetricPoint = Reeve.PluginHost.Protocol.Plugins.MetricPoint;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Metrics;

public sealed class PooledPluginMetersTests : IDisposable
{
    private const string Pool = "pool";
    private const string ProcessTag = "pool_process";

    private readonly SiloAddress first = SiloAddress.New(IPAddress.Parse("192.0.2.10"), 11111, 7);
    private readonly SiloAddress second = SiloAddress.New(IPAddress.Parse("192.0.2.11"), 11111, 8);
    private readonly SiloAddress third = SiloAddress.New(IPAddress.Parse("192.0.2.12"), 11111, 9);
    private readonly FakeTimeProvider clock = new();
    private readonly IPoolMembership membership = Substitute.For<IPoolMembership>();
    private readonly CapturingLogger logger = new();
    private readonly PooledPluginMeters meters;
    private readonly PoolHandlerRegistry registry = new();
    private readonly string prefix = "Reeve.Plugins.Mirror" + Guid.NewGuid().ToString("N");
    private readonly List<(string Meter, string? Process)> alive = [];
    private readonly List<(string Meter, string? Process)> completed = [];
    private readonly List<(string Meter, string? Process, long Value)> measured = [];
    private readonly MeterListener listener = new();
    private readonly Lock gate = new();
    private List<(SiloAddress Silo, SiloStatus Status)> rows;

    public PooledPluginMetersTests()
    {
        rows = [(first, SiloStatus.Active), (second, SiloStatus.Active)];
        membership.ReadAllAsync(Pool, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(Table()));
        meters = new PooledPluginMeters(_ => Pool, () => membership, clock, logger);
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name.StartsWith(prefix, StringComparison.Ordinal))
            {
                lock (gate)
                {
                    alive.Add((instrument.Meter.Name, ProcessOf(instrument)));
                }

                source.EnableMeasurementEvents(instrument);
            }
        };
        listener.MeasurementsCompleted = (instrument, _) =>
        {
            lock (gate)
            {
                completed.Add((instrument.Meter.Name, ProcessOf(instrument)));
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            lock (gate)
            {
                measured.Add((instrument.Meter.Name, tags.ToArray().FirstOrDefault(tag => tag.Key == ProcessTag).Value as string, value));
            }
        });
        listener.Start();
        meters.Register(registry, PoolHostObservers.IdOf("backend", Pool));
    }

    public void Dispose()
    {
        listener.Dispose();
        meters.Dispose();
    }

    [Fact]
    public async Task Two_pool_processes_that_report_the_same_meter_give_two_series_with_distinct_process_labels()
    {
        await SendAsync(first, Report(Guid.NewGuid(), "A", 1, 1));
        await SendAsync(second, Report(Guid.NewGuid(), "A", 1, 1));

        Held(measured).Select(entry => entry.Process).Should().BeEquivalentTo(first.ToParsableString(), second.ToParsableString());
        Held(alive).Select(entry => entry.Process).Should().BeEquivalentTo(first.ToParsableString(), second.ToParsableString());
        Held(completed).Should().BeEmpty();
    }

    [Fact]
    public async Task A_later_report_of_one_process_neither_rebuilds_nor_touches_the_series_of_the_other()
    {
        var firstProcess = Guid.NewGuid();
        await SendAsync(first, Report(firstProcess, "A", 1, 1));
        await SendAsync(second, Report(Guid.NewGuid(), "A", 1, 1));

        await SendAsync(first, Points(firstProcess, 1, 5));

        Held(completed).Should().BeEmpty();
        Held(alive).Should().HaveCount(2);
        Held(measured).Where(entry => entry.Process == first.ToParsableString()).Select(entry => entry.Value).Should().Equal(1, 5);
        Held(measured).Where(entry => entry.Process == second.ToParsableString()).Select(entry => entry.Value).Should().Equal(1);
    }

    [Fact]
    public async Task A_new_incarnation_of_a_pool_process_replaces_only_its_own_mirror()
    {
        await SendAsync(first, Report(Guid.NewGuid(), "A", 1, 1));
        await SendAsync(second, Report(Guid.NewGuid(), "A", 1, 1));

        await SendAsync(first, Report(Guid.NewGuid(), "B", 1, 1));

        Held(completed).Should().Equal((prefix + "A", first.ToParsableString()));
        Held(alive).Select(entry => entry.Meter).Should().BeEquivalentTo(prefix + "A", prefix + "A", prefix + "B");
    }

    [Fact]
    public async Task A_report_of_the_same_pool_process_that_contradicts_a_declaration_is_refused_and_leaves_the_other_process_alone()
    {
        var process = Guid.NewGuid();
        await SendAsync(first, Report(process, "A", 1, 1));
        await SendAsync(second, Report(Guid.NewGuid(), "A", 1, 1));

        var refused = async () => await SendAsync(first, Report(process, "B", 1, 1));

        (await refused.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        Held(completed).Should().BeEmpty();
    }

    [Fact]
    public async Task A_report_that_names_no_calling_process_is_refused()
    {
        var refused = async () => await SendAsync(null, Report(Guid.NewGuid(), "A", 1, 1));

        (await refused.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        Held(alive).Should().BeEmpty();
    }

    [Fact]
    public async Task A_plugin_tag_named_like_the_process_label_is_refused()
    {
        var report = Report(Guid.NewGuid(), "A", 1, 1) with { Points = [new MetricPoint(1, [new MetricTag(ProcessTag, JsonSerializer.SerializeToElement("x"))], 1)] };

        var refused = async () => await SendAsync(first, report);

        (await refused.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        Held(measured).Should().BeEmpty();
    }

    [Fact]
    public async Task The_samples_of_an_observable_instrument_carry_the_process_label()
    {
        var process = Guid.NewGuid();
        var report = new MetricsReport(
            [new MetricMeter(1, prefix + "O", null, [])],
            [new MetricInstrument(1, 1, "g", MetricInstrumentKind.ObservableGauge, true, null, null, [], null)],
            [],
            [new MetricObservation(1, [new MetricSample([new MetricTag("k", JsonSerializer.SerializeToElement("v"))], 3)])],
            [],
            0,
            process);
        await SendAsync(second, report);

        listener.RecordObservableInstruments();

        Held(measured).Should().Equal((prefix + "O", second.ToParsableString(), 3L));
    }

    [Fact]
    public async Task A_sweep_reads_no_membership_while_no_process_is_held()
    {
        await meters.SweepAsync(CancellationToken.None);

        await membership.DidNotReceive().ReadAllAsync(Pool, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_sweep_drops_the_mirror_of_a_process_that_left_the_membership_and_keeps_the_other()
    {
        await SendAsync(first, Report(Guid.NewGuid(), "A", 1, 1));
        await SendAsync(second, Report(Guid.NewGuid(), "A", 1, 1));
        rows = [(first, SiloStatus.Active)];

        await meters.SweepAsync(CancellationToken.None);

        Held(completed).Should().Equal((prefix + "A", second.ToParsableString()));
    }

    [Theory]
    [InlineData(SiloStatus.Dead)]
    [InlineData(SiloStatus.None)]
    public async Task A_sweep_drops_the_mirror_of_a_process_whose_row_is_dead(SiloStatus status)
    {
        await SendAsync(first, Report(Guid.NewGuid(), "A", 1, 1));
        await SendAsync(second, Report(Guid.NewGuid(), "A", 1, 1));
        rows = [(first, SiloStatus.Active), (second, status)];

        await meters.SweepAsync(CancellationToken.None);

        Held(completed).Should().Equal((prefix + "A", second.ToParsableString()));
    }

    [Theory]
    [InlineData(SiloStatus.Created)]
    [InlineData(SiloStatus.Joining)]
    [InlineData(SiloStatus.Active)]
    [InlineData(SiloStatus.Stopping)]
    [InlineData(SiloStatus.ShuttingDown)]
    public async Task A_sweep_keeps_the_mirror_of_a_process_whose_row_is_live_and_drops_one_without_a_row(SiloStatus status)
    {
        await SendAsync(first, Report(Guid.NewGuid(), "A", 1, 1));
        await SendAsync(second, Report(Guid.NewGuid(), "A", 1, 1));
        await SendAsync(third, Report(Guid.NewGuid(), "A", 1, 1));
        rows = [(first, SiloStatus.Active), (second, status)];

        await meters.SweepAsync(CancellationToken.None);

        Held(completed).Should().Equal((prefix + "A", third.ToParsableString()));
    }

    [Fact]
    public async Task A_sweep_drops_the_only_mirror_held_when_its_silo_is_dead_and_another_is_active()
    {
        await SendAsync(first, Report(Guid.NewGuid(), "A", 1, 1));
        rows = [(first, SiloStatus.Dead), (second, SiloStatus.Active)];

        await meters.SweepAsync(CancellationToken.None);

        Held(completed).Should().Equal((prefix + "A", first.ToParsableString()));
    }

    [Fact]
    public async Task A_sweep_keeps_the_only_mirror_held_when_its_silo_is_active()
    {
        await SendAsync(first, Report(Guid.NewGuid(), "A", 1, 1));
        rows = [(first, SiloStatus.Active), (second, SiloStatus.Active)];

        await meters.SweepAsync(CancellationToken.None);

        Held(completed).Should().BeEmpty();
    }

    [Fact]
    public async Task A_sweep_reads_the_membership_while_two_processes_are_held()
    {
        await SendAsync(first, Report(Guid.NewGuid(), "A", 1, 1));
        await SendAsync(second, Report(Guid.NewGuid(), "A", 1, 1));

        await meters.SweepAsync(CancellationToken.None);

        await membership.Received(1).ReadAllAsync(Pool, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_sweep_drops_every_mirror_when_the_readable_membership_lists_no_silo()
    {
        await SendAsync(first, Report(Guid.NewGuid(), "A", 1, 1));
        await SendAsync(second, Report(Guid.NewGuid(), "A", 1, 1));
        rows = [];

        await meters.SweepAsync(CancellationToken.None);

        Held(completed).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_pool_that_already_holds_the_most_processes_refuses_a_new_one_and_keeps_the_others()
    {
        var processes = Enumerable.Range(0, PooledPluginMeters.MaxMirroredProcesses).Select(Silo).ToList();
        foreach (var process in processes)
        {
            await SendAsync(process, Report(Guid.NewGuid(), "A", 1, 1));
        }

        var refused = async () => await SendAsync(Silo(PooledPluginMeters.MaxMirroredProcesses), Report(Guid.NewGuid(), "A", 1, 1));

        (await refused.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.Busy);
        Held(alive).Should().HaveCount(PooledPluginMeters.MaxMirroredProcesses);
        Held(completed).Should().BeEmpty();
    }

    [Fact]
    public async Task Repeated_refusals_of_further_processes_log_one_warning_that_names_the_pool_and_the_cap()
    {
        foreach (var process in Enumerable.Range(0, PooledPluginMeters.MaxMirroredProcesses).Select(Silo))
        {
            await SendAsync(process, Report(Guid.NewGuid(), "A", 1, 1));
        }

        for (var number = 0; number < 3; number++)
        {
            var refused = async () => await SendAsync(Silo(PooledPluginMeters.MaxMirroredProcesses + number), Report(Guid.NewGuid(), "A", 1, 1));
            await refused.Should().ThrowAsync<PoolCallException>();
        }

        var warnings = logger.Messages.Where(entry => entry.Level == LogLevel.Warning).ToList();
        warnings.Should().ContainSingle().Which.Message.Should().Contain(Pool).And.Contain(PooledPluginMeters.MaxMirroredProcesses.ToString());
    }

    [Fact]
    public void A_report_applied_to_a_disposed_mirror_is_refused_busy_instead_of_acknowledged()
    {
        var mirror = new MirroredMeters(first.ToParsableString());
        mirror.Dispose();

        var refused = () => mirror.Apply(Report(Guid.NewGuid(), "A", 1, 1));

        refused.Should().Throw<PoolCallException>().Which.Code.Should().Be(PoolCallCodes.Busy);
        Held(alive).Should().BeEmpty();
    }

    [Fact]
    public async Task A_report_that_reaches_a_released_mirror_is_refused_busy_so_the_pool_declares_again()
    {
        var process = Guid.NewGuid();
        await SendAsync(first, Report(process, "A", 1, 1));
        meters.Dispose();

        var refused = async () => await SendAsync(first, Points(process, 1, 5));

        (await refused.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.Busy);
    }

    [Fact]
    public async Task A_refused_first_report_leaves_no_entry_that_counts_against_the_most_processes()
    {
        var unknownInstrument = Points(Guid.NewGuid(), 99, 1);
        for (var number = 0; number < PooledPluginMeters.MaxMirroredProcesses; number++)
        {
            var refused = async () => await SendAsync(Silo(number), unknownInstrument);
            await refused.Should().ThrowAsync<PoolCallException>();
        }

        var accepted = async () => await SendAsync(Silo(PooledPluginMeters.MaxMirroredProcesses), Report(Guid.NewGuid(), "A", 1, 1));

        await accepted.Should().NotThrowAsync();
    }

    [Fact]
    public async Task The_series_of_a_process_still_export_after_the_other_process_with_the_same_meter_is_dropped()
    {
        var exporter = new CapturingExporter();
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(prefix + "*")
            .AddReader(new PeriodicExportingMetricReader(exporter, exportIntervalMilliseconds: Timeout.Infinite))
            .Build();
        var secondProcess = Guid.NewGuid();
        await SendAsync(first, Report(Guid.NewGuid(), "A", 1, 1));
        await SendAsync(second, Report(secondProcess, "A", 1, 1));
        rows = [(second, SiloStatus.Active)];
        await meters.SweepAsync(CancellationToken.None);
        await SendAsync(second, Points(secondProcess, 1, 5));
        exporter.Clear();

        provider.ForceFlush(5000);

        exporter.Series.Should().Contain((second.ToParsableString(), 6L));
    }

    [Fact]
    public async Task A_sweep_keeps_every_mirror_while_the_membership_cannot_be_read()
    {
        await SendAsync(first, Report(Guid.NewGuid(), "A", 1, 1));
        await SendAsync(second, Report(Guid.NewGuid(), "A", 1, 1));
        membership.ReadAllAsync(Pool, Arg.Any<CancellationToken>()).Returns<Task<MembershipTableData>>(_ => throw new InvalidOperationException("The store is away."));

        await meters.SweepAsync(CancellationToken.None);

        Held(completed).Should().BeEmpty();
    }

    [Fact]
    public async Task A_late_report_of_a_dropped_process_that_depends_on_its_declarations_is_refused()
    {
        var process = Guid.NewGuid();
        await SendAsync(first, Report(Guid.NewGuid(), "A", 1, 1));
        await SendAsync(second, Report(process, "A", 1, 1));
        rows = [(first, SiloStatus.Active)];
        await meters.SweepAsync(CancellationToken.None);

        var refused = async () => await SendAsync(second, Points(process, 1, 5));

        (await refused.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
    }

    [Fact]
    public async Task The_sweep_runs_every_interval_without_a_call()
    {
        await SendAsync(first, Report(Guid.NewGuid(), "A", 1, 1));
        await SendAsync(second, Report(Guid.NewGuid(), "A", 1, 1));
        rows = [(first, SiloStatus.Active)];
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.MeasurementsCompleted = (_, _) => dropped.TrySetResult();

        clock.Advance(PooledPluginMeters.SweepInterval);

        await dropped.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task The_mirror_is_released_when_the_pool_handlers_end()
    {
        using var ended = new CancellationTokenSource();
        var other = new PoolHandlerRegistry(ended.Token);
        meters.Register(other, PoolHostObservers.IdOf("backend", "other"));
        await SendAsync(first, Report(Guid.NewGuid(), "C", 1, 1), other);

        await ended.CancelAsync();

        Held(completed).Select(entry => entry.Meter).Should().Contain(prefix + "C");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ending_the_handlers_and_disposing_in_either_order_releases_the_mirror_and_stops_the_sweep_without_throwing(bool disposeFirst)
    {
        using var ended = new CancellationTokenSource();
        var other = new PoolHandlerRegistry(ended.Token);
        meters.Register(other, PoolHostObservers.IdOf("backend", "other"));
        await SendAsync(first, Report(Guid.NewGuid(), "D", 1, 1), other);

        var ending = async () =>
        {
            if (disposeFirst)
            {
                meters.Dispose();
                await ended.CancelAsync();
            }
            else
            {
                await ended.CancelAsync();
                meters.Dispose();
            }

            meters.Dispose();
        };

        await ending.Should().NotThrowAsync();
        Held(completed).Select(entry => entry.Meter).Should().Contain(prefix + "D");
    }

    private sealed class CapturingLogger : ILogger<PooledPluginMeters>
    {
        private readonly Lock entries = new();
        private readonly List<(LogLevel Level, string Message)> messages = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Messages
        {
            get
            {
                lock (entries)
                {
                    return [.. messages];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (entries)
            {
                messages.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    private static SiloAddress Silo(int number) => SiloAddress.New(IPAddress.Parse("192.0.2.12"), 11111, 100 + number);

    private sealed class CapturingExporter : BaseExporter<Metric>
    {
        private readonly Lock gate = new();
        private readonly List<(string Process, long Value)> series = [];

        public IReadOnlyList<(string Process, long Value)> Series
        {
            get
            {
                lock (gate)
                {
                    return [.. series];
                }
            }
        }

        public void Clear()
        {
            lock (gate)
            {
                series.Clear();
            }
        }

        public override ExportResult Export(in Batch<Metric> batch)
        {
            lock (gate)
            {
                foreach (var metric in batch)
                {
                    foreach (var point in metric.GetMetricPoints())
                    {
                        foreach (var tag in point.Tags)
                        {
                            if (tag.Key == ProcessTag)
                            {
                                series.Add(((string)tag.Value!, point.GetSumLong()));
                            }
                        }
                    }
                }
            }

            return ExportResult.Success;
        }
    }

    private static string? ProcessOf(Instrument instrument) =>
        instrument.Meter.Tags?.FirstOrDefault(tag => tag.Key == ProcessTag).Value as string;

    private MembershipTableData Table() =>
        new([.. rows.Select(row => Tuple.Create(new MembershipEntry { SiloAddress = row.Silo, Status = row.Status }, "etag"))], new TableVersion(1, "version"));

    private List<T> Held<T>(List<T> source)
    {
        lock (gate)
        {
            return [.. source];
        }
    }

    private MetricsReport Report(Guid process, string name, int meterId, int instrumentId) => new(
        [new MetricMeter(meterId, prefix + name, null, [])],
        [new MetricInstrument(instrumentId, meterId, "c", MetricInstrumentKind.Counter, true, null, null, [], null)],
        [new MetricPoint(instrumentId, [], 1)],
        [],
        [],
        0,
        process);

    private static MetricsReport Points(Guid process, int instrumentId, double value) => new(
        [],
        [],
        [new MetricPoint(instrumentId, [], value)],
        [],
        [],
        0,
        process);

    private Task SendAsync(SiloAddress? caller, MetricsReport report, PoolHandlerRegistry? from = null) =>
        (from ?? registry).TryFind(MetricsTargets.Report, out var handler)
            ? handler(new PoolRequestContext(MetricsTargets.Report, caller is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [PoolRequestMeta.Caller] = caller.ToParsableString() }), JsonSerializer.SerializeToElement(report, PoolPluginJson.Default.MetricsReport), CancellationToken.None)
            : throw new InvalidOperationException("The metrics handler is not registered.");
}
