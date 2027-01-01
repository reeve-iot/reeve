using System.Collections.Concurrent;
using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class DeviceGrainMoveTests : IAsyncLifetime
{
    private const string Temperature = "thermostat.currentTemperature";

    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly WatchedTime time = new();
    private readonly ConcurrentDictionary<string, StateWrites> writes = new();
    private readonly Guid device = Guid.NewGuid();

    private BackendTestCluster cluster = null!;

    private string ConnectionString => cluster.ConnectionString;

    private ClusterSilo First => cluster.Silos[0];

    private ClusterSilo Second => cluster.Silos[1];

    public async ValueTask InitializeAsync()
    {
        cluster = await BackendTestCluster.StartAsync(0, new SiloSetup
        {
            Clock = time,
            ServicesOfSilo = (services, silo) => DeviceRows.AddDeviceServices(
                services, DeviceRows.Pooled(cluster.ConnectionString), writes.GetOrAdd(silo, _ => new StateWrites())),
        });
        await cluster.AddSiloAsync();
        await cluster.AddSiloAsync();
    }

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task A_report_of_the_active_source_from_another_replica_moves_the_grain_with_its_versions_and_states()
    {
        var source = await OnTheFirstAsync(null);
        await ReportAsync(First, Active(source, 20));
        var moving = Active(source, 21);
        var moved = await ReportAsync(Second, moving);
        await LivesOnAsync(Second);

        var next = await ReportAsync(Second, Active(source, 22));

        next.StateVersion.Should().Be(moved.StateVersion + 1);
        next.ReplacedTypedStateJson.Should().Be(moving.TypedStateJson);
    }

    [Fact]
    public async Task A_value_repeated_after_the_move_is_not_new_to_the_telemetry_of_the_replica_that_takes_the_reports()
    {
        var source = await OnTheFirstAsync(null);
        var telemetry = new TelemetryLastValues();
        var series = new TelemetrySeriesKey(source, "temperature");
        var value = new TelemetryLastValue("20", DeviceRows.Start);
        var moving = await ReportAsync(Second, Active(source, 20));
        telemetry.Observe(source, moving.StateVersion);
        telemetry.Advance(new Dictionary<TelemetrySeriesKey, TelemetryLastValue> { [series] = value });
        await LivesOnAsync(Second);

        var repeated = await ReportAsync(Second, Active(source, 20));
        telemetry.Observe(source, repeated.StateVersion);

        telemetry.Read([series]).Should().ContainKey(series);
    }

    [Fact]
    public async Task Waiting_runs_and_commands_move_with_the_grain_and_a_command_lives_no_longer_for_it()
    {
        var source = await OnTheFirstAsync(null);
        var run = new WaitingRun(Guid.NewGuid(), Temperature, 1, Guid.NewGuid());
        var accepted = new AcceptedDeviceCommand("[1]", DeviceRows.Start);
        var finished = new FinishedDeviceCommand(
            Guid.NewGuid(), source, null, "set", null, default, null, DeviceRows.Start, DeviceRows.Start);
        await Grain(First).AttachAsync(run);
        await Grain(First).AcceptedAsync(accepted);
        await Grain(First).FinishedAsync(finished);
        time.Advance(TimeSpan.FromMilliseconds(1500));

        var moving = await ReportAsync(Second, Active(source, 20));
        await LivesOnAsync(Second);
        var carried = await Grain(Second).ReadAsync([source]);
        time.Advance(TimeSpan.FromMilliseconds(500));
        var later = await Grain(Second).ReadAsync([source]);
        time.Advance(TimeSpan.FromSeconds(8));
        var last = await Grain(Second).ReadAsync([source]);

        moving.WaitingRuns.Should().Equal(run);
        carried.WaitingRuns.Should().Equal(run);
        carried.Commands.Should().Equal(accepted);
        carried.FinishedCommands.Should().Equal(finished);
        later.Commands.Should().BeEmpty();
        later.FinishedCommands.Should().Equal(finished);
        last.FinishedCommands.Should().Equal(finished);
        last.WaitingRuns.Should().Equal(run);
    }

    [Fact]
    public async Task A_report_that_is_not_of_the_active_source_does_not_move_the_grain()
    {
        var source = await OnTheFirstAsync(null);

        await ReportAsync(Second, Active(source, 20) with { FromActiveSource = false });

        await StaysOnAsync(First);
    }

    [Fact]
    public async Task A_report_of_a_stopping_replica_does_not_move_the_grain()
    {
        var source = await OnTheFirstAsync(null);
        Second.Main.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        await ReportAsync(Second, Active(source, 20));

        await StaysOnAsync(First);
    }

    [Fact]
    public async Task Two_sources_reporting_on_two_replicas_leave_the_grain_with_the_active_one()
    {
        var sources = await DeviceRows.AddDeviceAsync(ConnectionString, device, null, null);
        await Grain(First).ReadAsync([]);
        await ReportAsync(Second, Active(sources[0], 20));
        await LivesOnAsync(Second);

        for (var round = 0; round < 3; round++)
        {
            await ReportAsync(First, Active(sources[1], 30 + round) with { FromActiveSource = false });
            await ReportAsync(Second, Active(sources[0], 21 + round));
        }

        await StaysOnAsync(Second);
    }

    [Fact]
    public async Task A_report_older_than_the_held_state_does_not_move_the_grain()
    {
        var source = await OnTheFirstAsync(
            new StoredState(DeviceRows.Typed(18, DeviceRows.Start), ObservedAtUtc: DeviceRows.Start, Version: 3));

        var answers = await States(Second).ReportAsync(
            device, [Active(source, 19) with { ObservedAtUtc = DeviceRows.Start.AddSeconds(-1) }], CancellationToken.None);

        answers.Should().ContainSingle().Which.Should().BeOfType<DeviceReportAnswer.OlderThanHeld>();
        await StaysOnAsync(First);
    }

    [Fact]
    public async Task A_report_of_a_source_of_another_device_does_not_move_the_grain()
    {
        await OnTheFirstAsync(null);

        var answers = await States(Second).ReportAsync(device, [Active(Guid.NewGuid(), 19)], CancellationToken.None);

        answers.Should().ContainSingle().Which.Should().BeOfType<DeviceReportAnswer.NotMySource>();
        await StaysOnAsync(First);
    }

    [Fact]
    public async Task Reports_sent_while_the_grain_moves_are_all_answered_with_consecutive_versions()
    {
        var source = await OnTheFirstAsync(null);
        await ReportAsync(First, Active(source, 19));
        var leaving = writes[First.Name];
        leaving.Hold();
        var moving = await ReportAsync(Second, Active(source, 20));
        await leaving.Reached.WaitAsync(Generous);

        var during = Enumerable.Range(0, 20).Select(index => ReportAsync(Second, Active(source, 21 + index))).ToArray();
        leaving.Release();
        var answers = await Task.WhenAll(during);

        answers.Select(answer => answer.StateVersion).Order().Should().Equal(
            Enumerable.Range(1, 20).Select(step => moving.StateVersion + step));
        await LivesOnAsync(Second);
        (await Grain(Second).ReadAsync([source])).Sources.Single().StateVersion.Should().Be(moving.StateVersion + 20);
    }

    [Fact]
    public async Task A_state_the_old_replica_could_not_store_is_stored_by_the_new_one_when_the_value_repeats()
    {
        var source = await OnTheFirstAsync(new StoredState(DeviceRows.Typed(18, DeviceRows.Start), Version: 3));
        writes[First.Name].Fail = true;
        await ReportAsync(First, Active(source, 20));
        await ReportAsync(Second, Active(source, 20));
        await LivesOnAsync(Second);

        var repeated = await ReportAsync(Second, Active(source, 20));
        time.Advance(Window);
        await Second.Main.GetRequiredService<DeviceStateWriter>().Writing.WaitAsync(Generous);

        var stored = (await DeviceRows.ReadAsync(ConnectionString, source))!;
        stored.Version.Should().Be(repeated.StateVersion);
        DeviceRows.TemperatureOf(stored.TypedJson!).Should().Be(20);
    }

    [Fact]
    public async Task The_grain_moves_although_the_old_replica_cannot_finish_storing_and_the_new_one_stores_a_repeat()
    {
        var source = await OnTheFirstAsync(null);
        var leaving = writes[First.Name];
        leaving.Hold();
        var moving = await ReportAsync(Second, Active(source, 20));
        await leaving.Reached.WaitAsync(Generous);

        time.Advance(DeviceGrain.MigrationStoreWait);
        await LivesOnAsync(Second);
        var repeated = await ReportAsync(Second, Active(source, 20));
        time.Advance(Window);
        await Second.Main.GetRequiredService<DeviceStateWriter>().Writing.WaitAsync(Generous);

        repeated.StateVersion.Should().Be(moving.StateVersion + 1);
        var stored = (await DeviceRows.ReadAsync(ConnectionString, source))!;
        stored.Version.Should().Be(repeated.StateVersion);
        DeviceRows.TemperatureOf(stored.TypedJson!).Should().Be(20);
        leaving.Release();
    }

    [Fact]
    public async Task A_report_that_names_a_replica_that_has_gone_leaves_the_grain_where_it_is()
    {
        var source = await OnTheFirstAsync(null);
        var gone = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 1), 1);

        var answers = await Grain(First).ReportAsync([Active(source, 20) with { TakenBy = gone }]);
        var next = await ReportAsync(First, Active(source, 21));

        next.StateVersion.Should().Be(((DeviceReportAnswer.Accepted)answers[0]).StateVersion + 1);
        await StaysOnAsync(First);
    }

    private static DeviceReport Active(Guid source, double temperature) =>
        new(source, null, DeviceRows.Typed(temperature, DeviceRows.Start), DeviceRows.Start, null, [Temperature], FromActiveSource: true);

    private static GrainDeviceStates States(ClusterSilo silo) =>
        new(
            silo.Main.GetRequiredService<IBackendCluster>(),
            silo.Main.GetRequiredService<DeviceStateWriter>(),
            silo.Main.GetRequiredService<BackendReplicas>(),
            silo.Main.GetRequiredService<IHostApplicationLifetime>());

    private async Task<DeviceReportAnswer.Accepted> ReportAsync(ClusterSilo silo, DeviceReport report) =>
        (await States(silo).ReportAsync(device, [report], CancellationToken.None))
            .Should().ContainSingle().Which.Should().BeOfType<DeviceReportAnswer.Accepted>().Subject;

    private IDeviceGrain Grain(ClusterSilo silo) => silo.Grains.GetGrain<IDeviceGrain>(device);

    private async Task<Guid> OnTheFirstAsync(StoredState? stored)
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [stored]))[0];
        await Grain(First).ReadAsync([]);
        await StaysOnAsync(First);
        return source;
    }

    private async Task<SiloAddress?> HostAsync() =>
        await First.Grains.GetGrain<IManagementGrain>(0).GetActivationAddress(Grain(First));

    private Task LivesOnAsync(ClusterSilo silo) =>
        Spin.UntilAsync(async () => silo.Address.Equals(await HostAsync()), Generous, $"the grain did not move to {silo.Name}");

    private async Task StaysOnAsync(ClusterSilo silo)
    {
        await Grain(First).ReadAsync([]);
        (await HostAsync()).Should().Be(silo.Address);
    }
}
