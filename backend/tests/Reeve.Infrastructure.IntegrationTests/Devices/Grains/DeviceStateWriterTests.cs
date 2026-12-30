using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class DeviceStateWriterTests : IAsyncLifetime
{
    private const string Unstorable = """{"n":1e200000}""";

    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Instant = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly WatchedTime time = new();
    private readonly StateWrites writes = new();
    private readonly LogBook logs = new();
    private readonly Guid device = Guid.NewGuid();

    private ReeveDbContext database = null!;
    private ServiceProvider services = null!;
    private DeviceStateWriter writer = null!;

    private string ConnectionString => database.Database.GetConnectionString()!;

    public async ValueTask InitializeAsync()
    {
        database = await TestDbContextFactory.CreateAsync();
        var collection = new ServiceCollection();
        DeviceRows.AddDatabase(collection, ConnectionString, writes);
        services = collection.BuildServiceProvider();
        writer = new DeviceStateWriter(
            services.GetRequiredService<IServiceScopeFactory>(), time, new Logger<DeviceStateWriter>(logs));
    }

    public async ValueTask DisposeAsync()
    {
        writes.Release();
        writer.Dispose();
        await services.DisposeAsync();
        await database.DisposeAsync();
    }

    [Fact]
    public async Task With_nothing_offered_and_after_a_write_no_timer_is_armed_and_no_command_is_sent()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        time.Advance(TimeSpan.FromMinutes(10));
        var idle = (time.Armed, writes.Commands);
        writer.Offer(Row(source, 2, 20), changed: true);
        await PassAsync(Window);

        var sent = writes.Commands;
        time.Advance(TimeSpan.FromMinutes(10));
        await SettledAsync();

        idle.Should().Be((false, 0));
        time.Armed.Should().BeFalse();
        writes.Commands.Should().Be(sent);
        writes.Writes.Should().Be(1);
    }

    [Fact]
    public async Task A_time_only_row_is_written_one_minute_after_the_last_write_of_its_source()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        writer.Offer(Row(source, 2, 20), changed: true);
        await PassAsync(Window);
        writer.Offer(Row(source, 3, 20), changed: false);

        await PassAsync(Minute - Instant);
        var before = (await StoredAsync(source)).Version;
        await PassAsync(Instant);

        before.Should().Be(2);
        (await StoredAsync(source)).Version.Should().Be(3);
    }

    [Fact]
    public async Task A_time_only_row_of_a_source_not_written_yet_is_written_within_the_window()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        writer.Offer(Row(source, 2, 20), changed: false);

        await PassAsync(Window);

        (await StoredAsync(source)).Version.Should().Be(2);
    }

    [Fact]
    public async Task A_report_that_repeats_the_value_writes_only_its_times_and_version()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        writer.Offer(Row(source, 2, 20), changed: true);
        await PassAsync(Window);
        var row = await StateRowAsync(source);
        var reportedAt = DeviceRows.Start.AddSeconds(40);
        writer.Offer(Row(source, 3, 20) with { CapturedAtUtc = reportedAt, ObservedAtUtc = reportedAt }, changed: false);

        await PassAsync(Minute);

        (await StateRowAsync(source)).Should().Be(row, "the row with the documents is not written again");
        var stored = await StoredAsync(source);
        (stored.Version, stored.CapturedAtUtc, stored.ObservedAtUtc).Should().Be((3L, reportedAt, (DateTimeOffset?)reportedAt));
        DeviceRows.TemperatureOf(stored.TypedJson!).Should().Be(20);
        (writes.Writes, writes.ValueWrites).Should().Be((2, 1));
    }

    [Fact]
    public async Task A_repeat_offered_while_its_value_is_being_stored_does_not_lose_the_value_when_that_write_fails()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, new StoredState()))[0];
        writes.Hold();
        writer.Offer(Row(source, 2, 20), changed: true);
        time.Advance(Window);
        await writes.Reached.WaitAsync(Generous);
        writer.Offer(Row(source, 3, 20), changed: false);
        writes.Fail = true;
        writes.Release();
        await SettledAsync();
        writes.Fail = false;

        await PassAsync(Window);

        var stored = await StoredAsync(source);
        (stored.Version, DeviceRows.TemperatureOf(stored.TypedJson!)).Should().Be((3L, 20d));
    }

    [Fact]
    public async Task A_repeat_after_a_refused_value_stores_the_value_again()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, new StoredState(Version: 5)))[0];
        writer.Offer(Row(source, 4, 20), changed: true);
        await PassAsync(Window);
        writer.Offer(Row(source, 6, 20), changed: false);

        await PassAsync(Minute);

        var stored = await StoredAsync(source);
        (stored.Version, DeviceRows.TemperatureOf(stored.TypedJson!)).Should().Be((6L, 20d));
    }

    [Fact]
    public async Task A_value_that_changes_again_while_the_one_before_is_being_stored_is_stored_next()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, new StoredState()))[0];
        writes.Hold();
        writer.Offer(Row(source, 2, 20), changed: true);
        time.Advance(Window);
        await writes.Reached.WaitAsync(Generous);
        writer.Offer(Row(source, 3, 21), changed: true);
        writes.Release();
        await SettledAsync();

        await PassAsync(Window);

        var stored = await StoredAsync(source);
        (stored.Version, DeviceRows.TemperatureOf(stored.TypedJson!)).Should().Be((3L, 21d));
    }

    [Fact]
    public async Task A_repeat_after_a_refused_repeat_stores_the_value()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, new StoredState(Version: 5)))[0];
        writer.Offer(Row(source, 4, 20), changed: false);
        await PassAsync(Window);
        writer.Offer(Row(source, 6, 20), changed: false);

        await PassAsync(Minute);

        var stored = await StoredAsync(source);
        (stored.Version, DeviceRows.TemperatureOf(stored.TypedJson!)).Should().Be((6L, 20d));
    }

    [Fact]
    public async Task A_refused_value_is_stored_by_a_repeat_that_comes_long_after()
    {
        var sources = await DeviceRows.AddDeviceAsync(ConnectionString, device, new StoredState(Version: 5), new StoredState());
        writer.Offer(Row(sources[0], 4, 20), changed: true);
        await PassAsync(Window);
        time.Advance(Minute + Minute);
        writer.Offer(Row(sources[1], 2, 30), changed: true);
        await PassAsync(Window);
        writer.Offer(Row(sources[0], 6, 20), changed: false);

        await PassAsync(Window);

        var stored = await StoredAsync(sources[0]);
        (stored.Version, DeviceRows.TemperatureOf(stored.TypedJson!)).Should().Be((6L, 20d));
    }

    [Fact]
    public async Task A_repeat_whose_answer_was_lost_is_written_again_without_a_warning()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, new StoredState(Version: 6)))[0];
        writer.Offer(Row(source, 6, 20), changed: false);

        await PassAsync(Window);

        logs.Count(LogLevel.Warning, "was refused").Should().Be(0);
    }

    [Fact]
    public async Task Changed_and_repeated_values_due_together_take_two_statements()
    {
        var sources = await DeviceRows.AddDeviceAsync(
            ConnectionString, device, new StoredState(), new StoredState(), new StoredState(), new StoredState());
        writer.Offer(Row(sources[0], 2, 20), changed: true);
        writer.Offer(Row(sources[1], 2, 21), changed: true);
        writer.Offer(Row(sources[2], 2, 22), changed: false);
        writer.Offer(Row(sources[3], 2, 23), changed: false);

        await PassAsync(Window);

        (writes.Writes, writes.ValueWrites).Should().Be((2, 1));
        foreach (var source in sources)
        {
            (await StoredAsync(source)).Version.Should().Be(2);
        }
    }

    [Fact]
    public async Task A_repeat_of_a_source_that_left_its_device_is_not_written()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, new StoredState()))[0];
        var other = Guid.NewGuid();
        await DeviceRows.AddDeviceAsync(ConnectionString, other, [null]);
        await DeviceRows.MoveSourceAsync(ConnectionString, source, other);
        var before = (await StoredAsync(source)).Version;
        writer.Offer(Row(source, before + 5, 20), changed: false);

        await PassAsync(Window);

        (await StoredAsync(source)).Version.Should().Be(before);
    }

    [Fact]
    public async Task Changes_within_the_window_give_one_statement_with_the_newest_values_at_the_deadline_of_the_first()
    {
        var sources = await DeviceRows.AddDeviceAsync(ConnectionString, device, null, null);
        writer.Offer(Row(sources[0], 2, 20), changed: true);
        time.Advance(TimeSpan.FromMilliseconds(200));
        writer.Offer(Row(sources[0], 3, 21), changed: true);
        writer.Offer(Row(sources[1], 2, 30), changed: true);
        writer.Offer(Row(sources[1], 3, 31), changed: false);

        await PassAsync(TimeSpan.FromMilliseconds(50));

        writes.Writes.Should().Be(1);
        var first = await StoredAsync(sources[0]);
        var second = await StoredAsync(sources[1]);
        (first.Version, DeviceRows.TemperatureOf(first.TypedJson!)).Should().Be((3L, 21d));
        (second.Version, DeviceRows.TemperatureOf(second.TypedJson!)).Should().Be((3L, 31d));
    }

    [Fact]
    public async Task A_failed_write_keeps_the_rows_and_the_next_pass_stores_the_newest_with_one_warning_for_the_outage()
    {
        var sources = await DeviceRows.AddDeviceAsync(ConnectionString, device, null, null);
        writes.Fail = true;
        writer.Offer(Row(sources[0], 2, 20), changed: true);
        writer.Offer(Row(sources[1], 2, 30), changed: true);
        await PassAsync(Window);
        await PassAsync(Window);
        var duringOutage = await DeviceRows.ReadAsync(ConnectionString, sources[0]);
        writer.Offer(Row(sources[0], 3, 21), changed: true);

        writes.Fail = false;
        await PassAsync(Window);

        duringOutage.Should().BeNull();
        (await StoredAsync(sources[0])).Version.Should().Be(3);
        (await StoredAsync(sources[1])).Version.Should().Be(2);
        logs.Count(LogLevel.Warning, "failed").Should().Be(1);
        logs.Count(LogLevel.Information, "works again").Should().Be(1);
    }

    [Fact]
    public async Task A_flush_that_cannot_write_throws_and_keeps_the_row()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        writes.Fail = true;
        writer.Offer(Row(source, 2, 20), changed: true);

        var flush = () => writer.FlushAsync(CancellationToken.None);
        await flush.Should().ThrowAsync<Exception>();
        var held = writer.Unwritten().TryGet(source, device, out var row);
        writes.Fail = false;
        await writer.FlushAsync(CancellationToken.None);

        held.Should().BeTrue();
        row!.StateVersion.Should().Be(2);
        writer.Unwritten().TryGet(source, device, out _).Should().BeFalse();
        (await StoredAsync(source)).Version.Should().Be(2);
    }

    [Fact]
    public async Task A_flush_waits_for_the_running_pass_and_then_writes_what_arrived_meanwhile()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        writes.Hold();
        writer.Offer(Row(source, 2, 20), changed: true);
        time.Advance(Window);
        var pass = writer.Writing;
        await writes.Reached.WaitAsync(Generous);
        var inFlight = writer.Unwritten().TryGet(source, device, out var held) ? held.StateVersion : 0;
        writer.Offer(Row(source, 3, 21), changed: false);

        var flush = writer.FlushAsync(CancellationToken.None);
        var endedEarly = pass.IsCompleted || flush.IsCompleted;
        writes.Release();
        await flush.WaitAsync(Generous);

        endedEarly.Should().BeFalse();
        inFlight.Should().Be(2);
        (await StoredAsync(source)).Version.Should().Be(3);
    }

    [Fact]
    public async Task A_time_only_row_offered_while_the_first_write_runs_waits_its_minute()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        writes.Hold();
        writer.Offer(Row(source, 2, 20), changed: true);
        time.Advance(Window);
        await writes.Reached.WaitAsync(Generous);
        writer.Offer(Row(source, 3, 20), changed: false);
        writes.Release();
        await SettledAsync();

        await PassAsync(Minute - Instant);
        var before = writes.Writes;
        await PassAsync(Instant);

        before.Should().Be(1);
        (await StoredAsync(source)).Version.Should().Be(3);
    }

    [Fact]
    public async Task A_row_with_a_version_not_above_the_stored_one_changes_nothing_and_is_logged()
    {
        var source = (await DeviceRows.AddDeviceAsync(
            ConnectionString, device, new StoredState(DeviceRows.Typed(18, DeviceRows.Start), Version: 100)))[0];
        writer.Offer(Row(source, 100, 25), changed: true);

        await PassAsync(Window);

        var stored = await StoredAsync(source);
        (stored.Version, DeviceRows.TemperatureOf(stored.TypedJson!)).Should().Be((100L, 18d));
        logs.Count(LogLevel.Warning, "refused by the stored version").Should().Be(1);
    }

    [Fact]
    public async Task A_row_older_than_the_held_one_is_not_taken_and_is_logged()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        writer.Offer(Row(source, 5, 20), changed: true);
        writer.Offer(Row(source, 4, 30), changed: true);

        await PassAsync(Window);

        (await StoredAsync(source)).Version.Should().Be(5);
        logs.Count(LogLevel.Warning, "not newer than the one already held").Should().Be(1);
    }

    [Fact]
    public async Task A_row_of_a_source_that_moved_to_another_device_is_not_written()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        var other = Guid.NewGuid();
        await DeviceRows.AddDeviceAsync(ConnectionString, other, [null]);
        writer.Offer(Row(source, 2, 20), changed: true);
        await DeviceRows.MoveSourceAsync(ConnectionString, source, other);

        await PassAsync(Window);

        (await DeviceRows.ReadAsync(ConnectionString, source)).Should().BeNull();
        writer.Unwritten().TryGet(source, device, out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_waiting_row_of_the_former_device_does_not_refuse_the_first_row_of_the_new_one()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        var other = Guid.NewGuid();
        await DeviceRows.AddDeviceAsync(ConnectionString, other, [null]);
        writer.Offer(Row(source, 10, 20), changed: true);
        await DeviceRows.MoveSourceAsync(ConnectionString, source, other);
        writer.Offer(Row(source, 5, 30) with { LogicalDeviceId = other }, changed: true);

        await PassAsync(Window);

        var stored = await StoredAsync(source);
        (stored.Version, DeviceRows.TemperatureOf(stored.TypedJson!)).Should().Be((5L, 30d));
        logs.Count(LogLevel.Warning, "refused").Should().Be(0);
        logs.Count(LogLevel.Warning, "not newer").Should().Be(0);
    }

    [Fact]
    public async Task A_row_the_database_rejects_is_dropped_and_logged_while_the_others_are_stored()
    {
        var sources = await DeviceRows.AddDeviceAsync(ConnectionString, device, null, null);
        writer.Offer(Row(sources[0], 2, 20) with { RawPayloadJson = Unstorable }, changed: true);
        writer.Offer(Row(sources[1], 2, 30), changed: true);

        await writer.FlushAsync(CancellationToken.None);

        (await StoredAsync(sources[1])).Version.Should().Be(2);
        (await DeviceRows.ReadAsync(ConnectionString, sources[0])).Should().BeNull();
        writer.Unwritten().TryGet(sources[0], device, out _).Should().BeFalse();
        logs.Count(LogLevel.Warning, $"source {sources[0]} of device {device} was dropped").Should().Be(1);
    }

    [Fact]
    public async Task An_outage_while_the_rows_are_stored_one_by_one_keeps_those_not_reached()
    {
        var sources = await DeviceRows.AddDeviceAsync(ConnectionString, device, null, null, null);
        writer.Offer(Row(sources[0], 2, 20) with { RawPayloadJson = Unstorable }, changed: true);
        writer.Offer(Row(sources[1], 2, 30), changed: true);
        writer.Offer(Row(sources[2], 2, 40), changed: true);
        writes.FailAfter = 2;
        await PassAsync(Window);
        var held = sources.Select(source => writer.Unwritten().TryGet(source, device, out _)).ToArray();

        writes.FailAfter = int.MaxValue;
        await PassAsync(Window);

        held.Should().Equal(false, true, true);
        (await StoredAsync(sources[1])).Version.Should().Be(2);
        (await StoredAsync(sources[2])).Version.Should().Be(2);
    }

    [Fact]
    public async Task A_rejected_value_that_is_reported_again_unchanged_waits_its_minute()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        writer.Offer(Row(source, 2, 20) with { RawPayloadJson = Unstorable }, changed: true);
        await PassAsync(Window);
        writer.Offer(Row(source, 3, 20) with { RawPayloadJson = Unstorable }, changed: false);

        await PassAsync(Minute - Instant);
        var withinTheMinute = logs.Count(LogLevel.Warning, "rejected");
        await PassAsync(Instant);

        withinTheMinute.Should().Be(1);
        logs.Count(LogLevel.Warning, "rejected").Should().Be(2);
    }

    [Fact]
    public async Task A_row_with_instants_in_another_offset_is_stored_with_the_same_instants()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, [null]))[0];
        var local = DeviceRows.Start.ToOffset(TimeSpan.FromHours(2));
        writer.Offer(Row(source, 2, 20) with { CapturedAtUtc = local, ObservedAtUtc = local }, changed: true);

        await writer.FlushAsync(CancellationToken.None);

        var stored = await StoredAsync(source);
        stored.CapturedAtUtc.Should().Be(DeviceRows.Start);
        stored.ObservedAtUtc.Should().Be(DeviceRows.Start);
    }

    [Fact]
    public async Task A_write_leaves_the_capability_descriptor_of_the_row_as_it_was()
    {
        const string descriptor = """{"capabilities": ["thermostat"]}""";
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, new StoredState(DescriptorJson: descriptor)))[0];
        writer.Offer(Row(source, 2, 20), changed: true);

        await PassAsync(Window);

        var stored = await StoredAsync(source);
        stored.Version.Should().Be(2);
        stored.DescriptorJson.Should().Be(descriptor);
    }

    [Fact]
    public async Task A_row_older_than_what_was_last_heard_is_stored_and_the_last_seen_stays()
    {
        var source = (await DeviceRows.AddDeviceAsync(ConnectionString, device, new StoredState()))[0];
        var heard = DeviceRows.Start.AddHours(1);
        await database.Database.ExecuteSqlAsync(
            $"UPDATE core.device_last_reports SET last_seen_at_utc = {heard} WHERE device_source_id = {source}");
        var captured = DeviceRows.Start.AddMinutes(1);
        writer.Offer(Row(source, 2, 20) with { CapturedAtUtc = captured }, changed: true);

        await PassAsync(Window);

        var stored = await StoredAsync(source);
        (stored.Version, DeviceRows.TemperatureOf(stored.TypedJson!), stored.CapturedAtUtc).Should().Be((2L, 20d, captured));
        (await database.DeviceCurrentStates.AsNoTracking().SingleAsync(state => state.DeviceSourceId == source)).LastSeenAtUtc
            .Should().Be(heard);
    }

    private Task<string> StateRowAsync(Guid source) => database.Database.SqlQuery<string>(
        $"SELECT ctid::text || ' ' || xmin::text AS \"Value\" FROM core.device_current_states WHERE device_source_id = {source}")
        .SingleAsync();

    private DeviceStateRow Row(Guid source, long version, double temperature) => new(
        source, device, null, DeviceRows.Typed(temperature, DeviceRows.Start), DeviceRows.Start, null, version);

    private async Task PassAsync(TimeSpan after)
    {
        time.Advance(after);
        await SettledAsync();
    }

    private Task SettledAsync() => writer.Writing.WaitAsync(Generous);

    private async Task<StoredRow> StoredAsync(Guid source) => (await DeviceRows.ReadAsync(ConnectionString, source))!;
}
