using System.Text.Json;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class DeviceGrainTests : IAsyncLifetime
{
    private const long Leap = 1L << 20;
    private const string Temperature = "thermostat.currentTemperature";

    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly WatchedTime time = new();
    private readonly StateWrites writes = new();
    private readonly Guid device = Guid.NewGuid();

    private BackendTestCluster cluster = null!;

    private string ConnectionString => cluster.ConnectionString;

    public async ValueTask InitializeAsync()
    {
        cluster = await BackendTestCluster.StartAsync(0, new SiloSetup
        {
            Clock = time,
            Services = services => DeviceRows.AddDeviceServices(services, DeviceRows.Pooled(cluster.ConnectionString), writes),
        });
        await cluster.AddSiloAsync();
    }

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task Activation_answers_the_stored_state_of_each_source_with_a_leap_and_lists_no_source_without_state()
    {
        var sources = await DeviceRows.AddDeviceAsync(
            ConnectionString, device, new StoredState(DeviceRows.Typed(18, DeviceRows.Start), """{"t": 18}""", DeviceRows.Start, 7), null);

        var reading = await Grain().ReadAsync([]);

        var held = reading.Sources.Should().ContainSingle().Which;
        held.SourceId.Should().Be(sources[0]);
        held.StateVersion.Should().Be(7 + Leap);
        held.ObservedAtUtc.Should().Be(DeviceRows.Start);
        held.CapturedAtUtc.Should().Be(DeviceRows.Start);
        DeviceRows.TemperatureOf(held.TypedStateJson!).Should().Be(18);
        held.RawPayloadJson.Should().Contain("18");
    }

    [Fact]
    public async Task Reports_of_one_call_are_answered_in_order_with_rising_versions_and_the_typed_state_each_replaced()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        var first = Report(source, 20);
        var second = Report(source, 21);

        var answers = await Grain().ReportAsync([first, second]);

        var accepted = answers.Cast<DeviceReportAnswer.Accepted>().ToArray();
        accepted.Select(answer => answer.StateVersion).Should().Equal(Leap + 1, Leap + 2);
        accepted.Select(answer => answer.ReplacedTypedStateJson).Should().Equal(null, first.TypedStateJson);
    }

    [Fact]
    public async Task A_report_observed_before_the_held_state_changes_nothing_while_an_equal_or_unknown_instant_is_accepted()
    {
        var source = (await DeviceRows.AddDeviceAsync(
            ConnectionString, device, new StoredState(DeviceRows.Typed(18, DeviceRows.Start), ObservedAtUtc: DeviceRows.Start, Version: 3)))[0];

        var older = (await Grain().ReportAsync([Report(source, 19, DeviceRows.Start.AddSeconds(-1))]))[0];
        var unchanged = (await Grain().ReadAsync([])).Sources[0];
        var equal = (await Grain().ReportAsync([Report(source, 20, DeviceRows.Start)]))[0];
        var withoutReported = (await Grain().ReportAsync([Report(source, 21)]))[0];
        var withoutHeld = (await Grain().ReportAsync([Report(source, 22, DeviceRows.Start.AddDays(-1))]))[0];

        older.Should().BeOfType<DeviceReportAnswer.OlderThanHeld>();
        (unchanged.StateVersion, DeviceRows.TemperatureOf(unchanged.TypedStateJson!)).Should().Be((3 + Leap, 18d));
        equal.Should().BeOfType<DeviceReportAnswer.Accepted>().Which.StateVersion.Should().Be(4 + Leap);
        withoutReported.Should().BeOfType<DeviceReportAnswer.Accepted>().Which.StateVersion.Should().Be(5 + Leap);
        withoutHeld.Should().BeOfType<DeviceReportAnswer.Accepted>().Which.StateVersion.Should().Be(6 + Leap);
    }

    [Fact]
    public async Task A_source_added_after_activation_is_found_by_its_report_and_a_source_of_another_device_is_not_mine()
    {
        await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]);
        var stranger = (await DeviceRows.AddDeviceAsync(ConnectionString, Guid.NewGuid(), [null]))[0];
        await Grain().ReadAsync([]);
        var added = await DeviceRows.AddSourceAsync(ConnectionString, device, new StoredState(Version: 4));

        var answers = await Grain().ReportAsync([Report(stranger, 20), Report(added, 21)]);

        answers[0].Should().BeOfType<DeviceReportAnswer.NotMySource>();
        answers[1].Should().BeOfType<DeviceReportAnswer.Accepted>().Which.StateVersion.Should().Be(4 + Leap + 1);
    }

    [Fact]
    public async Task An_accepted_report_names_only_the_runs_waiting_on_a_reported_property()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        var waiting = new WaitingRun(Guid.NewGuid(), Temperature, 2, Guid.NewGuid());
        var elsewhere = new WaitingRun(Guid.NewGuid(), "light.brightness", 2, Guid.NewGuid());
        await Grain().AttachAsync(waiting);
        await Grain().AttachAsync(elsewhere);

        var answer = (await Grain().ReportAsync([Report(source, 20)]))[0];

        answer.Should().BeOfType<DeviceReportAnswer.Accepted>().Which.WaitingRuns.Should().Equal(waiting);
    }

    [Fact]
    public async Task An_older_wait_neither_replaces_nor_detaches_the_held_one()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        var held = new WaitingRun(Guid.NewGuid(), Temperature, 3, Guid.NewGuid());
        await Grain().AttachAsync(held);
        await Grain().AttachAsync(held with { WaitSequence = 2, Property = "light.brightness" });
        await Grain().DetachAsync(held.ExecutionId, 2);

        var kept = (await Grain().ReportAsync([Report(source, 20)]))[0];
        await Grain().DetachAsync(held.ExecutionId, 3);
        var detached = (await Grain().ReportAsync([Report(source, 21)]))[0];

        kept.Should().BeOfType<DeviceReportAnswer.Accepted>().Which.WaitingRuns.Should().Equal(held);
        detached.Should().BeOfType<DeviceReportAnswer.Accepted>().Which.WaitingRuns.Should().BeEmpty();
    }

    [Fact]
    public async Task Attaching_answers_the_held_states()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        var report = Report(source, 20);
        await Grain().ReportAsync([report]);

        var held = await Grain().AttachAsync(new WaitingRun(Guid.NewGuid(), Temperature, 1, Guid.NewGuid()));

        held.Should().ContainSingle().Which.TypedStateJson.Should().Be(report.TypedStateJson);
    }

    [Fact]
    public async Task A_command_is_read_newest_issued_first_and_forgotten_after_two_seconds()
    {
        await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]);
        var older = new AcceptedDeviceCommand("[1]", DeviceRows.Start.AddSeconds(-2));
        var newer = new AcceptedDeviceCommand("[2]", DeviceRows.Start.AddSeconds(-1));
        await Grain().AcceptedAsync(newer);
        await Grain().AcceptedAsync(older);
        time.Advance(TimeSpan.FromMilliseconds(1999));

        var held = (await Grain().ReadAsync([])).Commands;
        time.Advance(TimeSpan.FromMilliseconds(1));
        var forgotten = (await Grain().ReadAsync([])).Commands;

        held.Should().Equal(newer, older);
        forgotten.Should().BeEmpty();
    }

    [Fact]
    public async Task Reports_that_differ_from_the_stored_state_only_in_time_and_layout_are_not_written_within_the_minute()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        var raw = """{"b":1,"a":2}""";
        await Grain().ReportAsync([Report(source, 20) with { RawPayloadJson = raw }]);
        await PassAsync(Window);
        await Grain().ResetAsync();

        await Grain().ReportAsync([Report(source, 20, updatedAt: DeviceRows.Start.AddSeconds(5)) with { RawPayloadJson = raw }]);
        await PassAsync(Window);
        await Grain().ReportAsync([Report(source, 20, updatedAt: DeviceRows.Start.AddSeconds(9)) with { RawPayloadJson = raw }]);
        await PassAsync(TimeSpan.FromSeconds(30));

        writes.Writes.Should().Be(1);
    }

    [Theory]
    [InlineData(21, """{"t":1}""")]
    [InlineData(20, """{"t":2}""")]
    [InlineData(20, null)]
    public async Task A_report_that_changes_the_typed_or_raw_state_is_written_within_the_window(double temperature, string? raw)
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        await Grain().ReportAsync([Report(source, 20) with { RawPayloadJson = """{"t":1}""" }]);
        await PassAsync(Window);

        await Grain().ReportAsync([Report(source, temperature) with { RawPayloadJson = raw }]);
        await PassAsync(Window);

        writes.Writes.Should().Be(2);
    }

    [Fact]
    public async Task A_reset_writes_what_is_held_first_and_the_next_activation_continues_from_it()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        await Grain().ReportAsync([Report(source, 20)]);

        await Grain().ResetAsync();
        var stored = (await DeviceRows.ReadAsync(ConnectionString, source))!;
        var reread = (await Grain().ReadAsync([])).Sources.Should().ContainSingle().Which;

        stored.Version.Should().Be(Leap + 1);
        reread.StateVersion.Should().Be(Leap + 1 + Leap);
        DeviceRows.TemperatureOf(reread.TypedStateJson!).Should().Be(20);
    }

    [Fact]
    public async Task Stopping_the_silo_writes_the_last_reports()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        await Grain().ReportAsync([Report(source, 20)]);
        var before = await DeviceRows.ReadAsync(ConnectionString, source);

        await cluster.StopAsync(cluster.Silos[0]);

        before.Should().BeNull();
        (await DeviceRows.ReadAsync(ConnectionString, source))!.Version.Should().Be(Leap + 1);
    }

    [Fact]
    public async Task The_next_activation_on_another_replica_answers_the_last_report_taken_on_a_stopped_one()
    {
        ClusterSilo survivor = null!;
        DeviceReading? reading = null;
        var stopping = await cluster.AddSiloAsync(new SiloSetup
        {
            Clock = time,
            Services = services =>
            {
                services.AddSingleton<IAfterSiloStop>(new AfterTheSilo(
                    async () => reading = await survivor.Grains.GetGrain<IDeviceGrain>(device).ReadAsync([])));
                DeviceRows.AddDeviceServices(services, DeviceRows.Pooled(ConnectionString), writes);
            },
        });
        survivor = cluster.Silos[0];
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        await stopping.Grains.GetGrain<IDeviceGrain>(device).ReportAsync([Report(source, 20)]);

        await cluster.StopAsync(stopping);

        var held = reading!.Sources.Should().ContainSingle().Which;
        DeviceRows.TemperatureOf(held.TypedStateJson!).Should().Be(20);
    }

    [Fact]
    public async Task After_a_crash_the_versions_are_higher_than_any_a_pool_accepted_before_it()
    {
        var survivor = await cluster.AddSiloAsync();
        var crashing = cluster.Silos[0];
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, new StoredState(Version: 5)))[0];
        var grain = crashing.Grains.GetGrain<IDeviceGrain>(device);
        await grain.ReportAsync([Report(source, 20)]);
        await crashing.Main.GetRequiredService<DeviceStateWriter>().FlushAsync(CancellationToken.None);
        var stored = (await DeviceRows.ReadAsync(ConnectionString, source))!.Version;
        var remote = survivor.Grains.GetGrain<IDeviceGrain>(device);
        var run = new WaitingRun(Guid.NewGuid(), Temperature, 1, Guid.NewGuid());
        var command = new AcceptedDeviceCommand("[1]", DeviceRows.Start);
        await remote.AttachAsync(run);
        var answers = await remote.ReportAsync([Report(source, 21), Report(source, 22)]);
        await remote.AcceptedAsync(command);
        var reading = await remote.ReadAsync([]);
        var lastBefore = ((DeviceReportAnswer.Accepted)answers[1]).StateVersion;
        await using var feeds = new PoolStateFeeds(Guid.NewGuid(), TimeProvider.System, NullLogger.Instance);
        var received = Channel.CreateUnbounded<TypedDeviceSnapshot>();
        feeds.Typed.Subscribe((snapshot, token) => received.Writer.WriteAsync(snapshot, token).AsTask());
        Deliver(feeds, source, lastBefore, 22);
        await received.Reader.ReadAsync().AsTask().WaitAsync(Generous);

        await cluster.KillAsync(crashing);
        var after = survivor.Grains.GetGrain<IDeviceGrain>(device);
        await Spin.UntilAsync(
            async () =>
            {
                try
                {
                    await after.ReadAsync([]);
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            },
            Generous,
            "the device did not activate on the surviving silo");
        var first = (DeviceReportAnswer.Accepted)(await after.ReportAsync([Report(source, 23)]))[0];
        Deliver(feeds, source, first.StateVersion, 23);

        var accepted = await received.Reader.ReadAsync().AsTask().WaitAsync(Generous);
        accepted.Properties["currentTemperature"].GetDouble().Should().Be(23);
        stored.Should().Be(5 + Leap + 1);
        ((DeviceReportAnswer.Accepted)answers[1]).WaitingRuns.Should().Equal(run);
        reading.Commands.Should().Equal(command);
        DeviceRows.TemperatureOf(reading.Sources.Single().TypedStateJson!).Should().Be(22);
        first.StateVersion.Should().BeGreaterThan(lastBefore);
    }

    [Fact]
    public async Task Three_hundred_devices_read_at_once_on_the_default_pool_all_answer_their_state()
    {
        var devices = Enumerable.Range(0, 300).Select(index => (Id: Guid.NewGuid(), Temperature: (double)index)).ToArray();
        foreach (var (id, temperature) in devices)
        {
            await DeviceRows.AddDeviceAsync(
                ConnectionString, id, new StoredState(DeviceRows.Typed(temperature, DeviceRows.Start)));
        }

        var readings = await Task.WhenAll(devices.Select(seeded => cluster.Silos[0].Grains.GetGrain<IDeviceGrain>(seeded.Id).ReadAsync([])));

        readings.Select(reading => DeviceRows.TemperatureOf(reading.Sources.Single().TypedStateJson!))
            .Should().Equal(devices.Select(seeded => seeded.Temperature));
    }

    private static void Deliver(PoolStateFeeds feeds, Guid source, long version, double temperature) =>
        feeds.Deliver(new FeedFrame(
            PoolFeedChannel.Typed,
            JsonSerializer.SerializeToUtf8Bytes(
                new TypedSnapshotWire(
                    Guid.Empty, "source", "Light", true,
                    new Dictionary<string, JsonElement> { ["currentTemperature"] = JsonSerializer.SerializeToElement(temperature) },
                    DeviceRows.Start, source, version),
                PoolFeedJson.Default.TypedSnapshotWire),
            Guid.Empty,
            version));

    private static DeviceReport Report(
        Guid source, double temperature, DateTimeOffset? observedAt = null, DateTimeOffset? updatedAt = null) =>
        new(source, null, DeviceRows.Typed(temperature, updatedAt ?? DeviceRows.Start), DeviceRows.Start, observedAt, [Temperature]);

    private IDeviceGrain Grain() => cluster.Silos[0].Grains.GetGrain<IDeviceGrain>(device);

    private async Task PassAsync(TimeSpan after)
    {
        time.Advance(after);
        await cluster.Silos[0].Main.GetRequiredService<DeviceStateWriter>().Writing.WaitAsync(Generous);
    }

    private sealed class AfterTheSilo(Func<Task> work) : IAfterSiloStop
    {
        public Task AfterSiloStopAsync(CancellationToken cancellationToken) => work();
    }
}
