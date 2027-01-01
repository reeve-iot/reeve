using System.Net;
using AwesomeAssertions;
using Orleans.Runtime;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;

namespace Reeve.Infrastructure.Tests.Devices.Grains;

[Collection(GrainResponseTimeLimitCollection.Name)]
public sealed class DeviceGrainTests : IAsyncLifetime
{
    private const string Temperature = "thermostat.currentTemperature";
    private const DeviceWakeParts Everything =
        DeviceWakeParts.Sources | DeviceWakeParts.WaitingRuns | DeviceWakeParts.Commands;

    private DeviceGrainCluster cluster = null!;
    private Guid device;
    private Guid source;

    public async ValueTask InitializeAsync()
    {
        cluster = await DeviceGrainCluster.StartAsync();
        (device, source) = await cluster.AddDeviceAsync();
        await cluster.Grain(device).ReadAsync([]);
    }

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task A_report_taken_by_another_replica_moves_the_grain_with_its_versions_states_and_waiting_runs()
    {
        var run = new WaitingRun(Guid.NewGuid(), Temperature, 1, Guid.NewGuid());
        await cluster.Grain(device).AttachAsync(run);
        var moving = await ReportAsync(Report(21) with { TakenBy = cluster.Second });
        await cluster.ArrivedOnSecondAsync(device);

        var carried = await cluster.Grain(device).ReadAsync([source]);
        var next = await ReportAsync(Report(22));

        (await cluster.HostOfAsync(device)).Should().Be(cluster.Second);
        carried.Sources.Should().ContainSingle().Which.StateVersion.Should().Be(moving.StateVersion);
        carried.WaitingRuns.Should().Equal(run);
        next.StateVersion.Should().Be(moving.StateVersion + 1);
        next.ReplacedTypedStateJson.Should().Be(Report(21).TypedStateJson);
        next.WaitingRuns.Should().Equal(run);
    }

    [Fact]
    public async Task A_command_lives_no_longer_because_its_grain_moved()
    {
        var accepted = new AcceptedDeviceCommand("[1]", cluster.Time.GetUtcNow());
        var finished = Finished("set");
        await cluster.Grain(device).AcceptedAsync(accepted);
        await cluster.Grain(device).FinishedAsync(finished);
        cluster.Time.Advance(TimeSpan.FromMilliseconds(1500));
        await ReportAsync(Report(21) with { TakenBy = cluster.Second });
        await cluster.ArrivedOnSecondAsync(device);

        var carried = await cluster.Grain(device).ReadAsync([]);
        cluster.Time.Advance(TimeSpan.FromMilliseconds(500));
        var later = await cluster.Grain(device).ReadAsync([]);
        cluster.Time.Advance(TimeSpan.FromSeconds(8));
        var last = await cluster.Grain(device).ReadAsync([]);

        (await cluster.HostOfAsync(device)).Should().Be(cluster.Second);
        carried.Commands.Should().Equal(accepted);
        carried.FinishedCommands.Should().Equal(finished);
        cluster.CarriedToSecond(device).Finished.Should().ContainSingle().Which.Age.Should().Be(TimeSpan.FromMilliseconds(1500));
        cluster.CarriedToSecond(device).HistoryLoaded.Should().BeTrue();
        later.Commands.Should().BeEmpty();
        later.FinishedCommands.Should().Equal(finished);
        last.FinishedCommands.Should().Equal(finished);
    }

    [Fact]
    public async Task Only_the_twenty_finished_commands_created_last_are_held()
    {
        var finished = Enumerable.Range(0, 21)
            .Select(index => Finished($"command-{index}", cluster.Time.GetUtcNow().AddSeconds(index - 21)))
            .ToArray();
        foreach (var command in finished.Reverse())
        {
            await cluster.Grain(device).FinishedAsync(command);
        }

        var reading = await cluster.Grain(device).ReadAsync([]);

        reading.FinishedCommands.Should().Equal(finished.Skip(1));
    }

    [Fact]
    public async Task A_finished_command_is_still_held_a_day_later()
    {
        var finished = Finished("set");
        await cluster.Grain(device).FinishedAsync(finished);

        cluster.Time.Advance(TimeSpan.FromDays(1));
        var reading = await cluster.Grain(device).ReadAsync([]);

        reading.FinishedCommands.Should().Equal(finished);
    }

    [Fact]
    public async Task A_finished_command_older_than_the_logs_retention_is_left_out()
    {
        var oldest = cluster.Time.GetUtcNow() - CommandCleanUpStep.Retention;
        var expired = Finished("expired", oldest.AddSeconds(-1));
        var expiring = Finished("expiring", oldest.AddMinutes(1));
        var recent = Finished("recent");
        foreach (var command in new[] { expired, expiring, recent })
        {
            await cluster.Grain(device).FinishedAsync(command);
        }

        var before = await cluster.Grain(device).ReadAsync([]);
        cluster.Time.Advance(TimeSpan.FromMinutes(2));
        var after = await cluster.Grain(device).ReadAsync([]);

        before.FinishedCommands.Should().Equal(expiring, recent);
        after.FinishedCommands.Should().Equal(recent);
    }

    [Fact]
    public async Task A_report_and_its_own_stored_row_are_held_once()
    {
        var row = Row(device);
        await cluster.AddCommandLogAsync(row);
        await cluster.Grain(device).ResetAsync();

        await cluster.Grain(device).FinishedAsync(FinishedDeviceCommand.Of(row));
        var reading = await cluster.Grain(device).ReadAsync([]);

        reading.FinishedCommands.Should().Equal(FinishedDeviceCommand.Of(row));
    }

    [Fact]
    public async Task A_command_right_before_a_reset_is_held_by_the_next_activation()
    {
        var row = Row(device);
        cluster.FirstCommandLog.Add(row);
        await cluster.Grain(device).FinishedAsync(FinishedDeviceCommand.Of(row));

        await cluster.Grain(device).ResetAsync();
        var reading = await cluster.Grain(device).ReadAsync([]);

        reading.FinishedCommands.Should().Equal(FinishedDeviceCommand.Of(row));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_grain_that_arrives_loads_the_commands_only_without_their_history(bool historyLoaded)
    {
        var (arriving, _) = await cluster.AddDeviceAsync();
        var row = Row(arriving);
        await cluster.AddCommandLogAsync(row);
        var carried = Finished("carried", cluster.Time.GetUtcNow().AddSeconds(1));
        cluster.ArrivesWith(arriving, new DeviceGrainState(
            [], [], [], [new CarriedFinishedCommand(carried, TimeSpan.Zero)], historyLoaded));

        var reading = await cluster.Grain(arriving).ReadAsync([]);

        reading.FinishedCommands.Should().Equal(
            historyLoaded ? new[] { carried } : [FinishedDeviceCommand.Of(row), carried]);
        cluster.Wakes.Of(arriving).Should().Equal(historyLoaded ? Array.Empty<DeviceWakeParts>() : [DeviceWakeParts.Commands]);
    }

    [Fact]
    public async Task A_run_keeps_its_newest_wait_until_that_wait_is_detached()
    {
        var older = new WaitingRun(Guid.NewGuid(), Temperature, 1, Guid.NewGuid());
        var newer = older with { WaitSequence = 2 };
        await cluster.Grain(device).AttachAsync(newer);
        await cluster.Grain(device).AttachAsync(older);
        await cluster.Grain(device).DetachAsync(older.ExecutionId, older.WaitSequence);
        var held = await cluster.Grain(device).ReadAsync([]);

        await cluster.Grain(device).DetachAsync(newer.ExecutionId, newer.WaitSequence);
        var detached = await cluster.Grain(device).ReadAsync([]);

        held.WaitingRuns.Should().Equal(newer);
        detached.WaitingRuns.Should().BeEmpty();
    }

    [Theory]
    [InlineData("nobody")]
    [InlineData("own replica")]
    [InlineData("replica that is gone")]
    public async Task A_report_taken_by_no_other_running_replica_leaves_the_grain_where_it_is(string taker)
    {
        var takenBy = taker switch
        {
            "own replica" => cluster.First,
            "replica that is gone" => SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 1), 1),
            _ => null,
        };

        await ReportAsync(Report(21) with { TakenBy = takenBy });
        await cluster.Grain(device).ReadAsync([]);

        (await cluster.HostOfAsync(device)).Should().Be(cluster.First);
    }

    [Fact]
    public async Task A_refused_report_neither_changes_the_state_nor_moves_the_grain()
    {
        var observed = cluster.Time.GetUtcNow();
        await ReportAsync(Report(21) with { ObservedAtUtc = observed });

        var answers = await cluster.Grain(device).ReportAsync(
        [
            Report(19) with { ObservedAtUtc = observed.AddSeconds(-1), TakenBy = cluster.Second },
            Report(18) with { SourceId = Guid.NewGuid(), TakenBy = cluster.Second },
        ]);
        var reading = await cluster.Grain(device).ReadAsync([source]);

        answers[0].Should().BeOfType<DeviceReportAnswer.OlderThanHeld>();
        answers[1].Should().BeOfType<DeviceReportAnswer.NotMySource>();
        reading.Sources.Should().ContainSingle().Which.TypedStateJson.Should().Be(Report(21).TypedStateJson);
        (await cluster.HostOfAsync(device)).Should().Be(cluster.First);
    }

    [Fact]
    public async Task A_move_waits_one_second_for_the_store_and_goes_on_without_it()
    {
        cluster.FirstStore.Hold();
        var moving = await ReportAsync(Report(21) with { TakenBy = cluster.Second });
        await cluster.FirstStore.Reached.WaitAsync(TestContext.Current.CancellationToken);

        cluster.Time.Advance(DeviceGrain.MigrationStoreWait);
        await cluster.ArrivedOnSecondAsync(device);
        var next = await ReportAsync(Report(22));

        next.StateVersion.Should().Be(moving.StateVersion + 1);
        (await cluster.HostOfAsync(device)).Should().Be(cluster.Second);
        cluster.Logs.EndedWithoutStore.Should().ContainSingle().Which.Should().BeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    public async Task A_reset_waits_for_the_store_however_long_it_takes_and_the_next_activation_starts_from_what_is_stored()
    {
        await ReportAsync(Report(21));
        cluster.FirstStore.Hold();
        var reset = cluster.Grain(device).ResetAsync();
        await cluster.FirstStore.Reached.WaitAsync(TestContext.Current.CancellationToken);

        cluster.Time.Advance(TimeSpan.FromMinutes(1));
        cluster.FirstStore.Release();
        await reset;
        var next = await ReportAsync(Report(22));

        cluster.Logs.EndedWithoutStore.Should().NotBeEmpty().And.AllSatisfy(
            failure => failure!.Message.Should().Be(UnreachableStateStore.Fault));
        next.ReplacedTypedStateJson.Should().BeNull();
        next.StateVersion.Should().Be(DeviceGrain.VersionLeap + 1);
    }

    [Fact]
    public async Task A_state_the_old_replica_could_not_store_is_written_in_full_by_the_new_one_when_the_value_repeats()
    {
        await ReportAsync(Report(21) with { TakenBy = cluster.Second });
        await cluster.ArrivedOnSecondAsync(device);
        await ReportAsync(Report(21));
        (await cluster.HostOfAsync(device)).Should().Be(cluster.Second);
        cluster.SecondStore.Hold();

        cluster.Time.Advance(TimeSpan.FromSeconds(1));
        await cluster.SecondStore.Reached.WaitAsync(TestContext.Current.CancellationToken);
        var reset = cluster.Grain(device).ResetAsync();
        cluster.SecondStore.Release();
        await reset;

        cluster.SecondStore.Statements.Should().NotBeEmpty().And.AllSatisfy(
            statement => statement.Should().Contain("INSERT INTO core.device_current_states"));
    }

    [Fact]
    public async Task A_grain_that_moves_with_its_state_loads_nothing_on_the_new_replica()
    {
        await ReportAsync(Report(21) with { TakenBy = cluster.Second });
        await cluster.ArrivedOnSecondAsync(device);

        await cluster.Grain(device).ReadAsync([source]);

        cluster.Wakes.Of(device).Should().Equal(Everything);
    }

    [Fact]
    public async Task A_source_the_grain_does_not_know_is_loaded_without_the_waiting_runs()
    {
        var added = await cluster.AddSourceAsync(device);

        await cluster.Grain(device).ReadAsync([added]);

        cluster.Wakes.Of(device).Should().Equal(Everything, DeviceWakeParts.Sources);
    }

    private FinishedDeviceCommand Finished(string name) => Finished(name, cluster.Time.GetUtcNow());

    private static FinishedDeviceCommand Finished(string name, DateTimeOffset at) => new(
        Guid.NewGuid(), null, null, name, null, default, null, at, at);

    private DeviceCommandLog Row(Guid deviceId)
    {
        var row = new DeviceCommandLog(
            Guid.NewGuid(), deviceId, null, "set", "[]", CommandExecutionStatus.Pending, cluster.Time.GetUtcNow());
        row.Complete(CommandExecutionStatus.Accepted, cluster.Time.GetUtcNow(), null);
        return row;
    }

    private DeviceReport Report(double temperature) =>
        new(source, null, $$"""{"currentTemperature":{{temperature}}}""", cluster.Time.GetUtcNow(), null, [Temperature]);

    private async Task<DeviceReportAnswer.Accepted> ReportAsync(DeviceReport report) =>
        (await cluster.Grain(device).ReportAsync([report]))
            .Should().ContainSingle().Which.Should().BeOfType<DeviceReportAnswer.Accepted>().Subject;
}
