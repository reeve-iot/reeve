using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationInstanceTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis)
{
    private static readonly Guid A = Guid.NewGuid();

    [Fact]
    public async Task A_repaired_cursor_lets_the_session_append_again()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        var future = new StreamId(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(), 3);
        await Db.HashSetAsync(ObservationKeys.Cur(Instance), "lastId", "0-1");
        await Db.ExecuteAsync("XSETID", (string)ObservationKeys.Stream(Instance)!, future.ToString());

        var append = () => Store.AppendAsync(Instance, A, [Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        await append.Should().ThrowAsync<ObservationStoreCorruptionException>();

        (await Store.RepairAsync(Instance)).Should().BeTrue();
        (await Store.ReadCursorAsync(Instance))!.LastId.Should().Be(future);
        var after = await Store.AppendAsync(Instance, A, [Data(3)], assignedQ: 3, shareBytes: 8 * MiB);

        after.Status.Should().Be(ObservationWriteStatus.Ok);
        after.Ids.Select(x => x.Q).Should().Equal(3);
        after.Ids[0].Id.Should().BeGreaterThan(future);
        (await EntriesAsync()).Where(e => !e["q"].IsNull).Select(e => Field(e, "q")).Should().Equal("1", "3");
    }

    [Fact]
    public async Task A_cursor_at_the_streams_last_id_is_left_as_it_is()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        var before = await Store.ReadCursorAsync(Instance);
        var rev = await Db.HashGetAsync(ObservationKeys.Cur(Instance), "rev");

        (await Store.RepairAsync(Instance)).Should().BeTrue();

        (await Store.ReadCursorAsync(Instance)).Should().Be(before);
        (await Db.HashGetAsync(ObservationKeys.Cur(Instance), "rev")).Should().Be(rev);
    }

    [Fact]
    public async Task A_cursor_past_the_stream_is_left_as_it_is()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        var past = new StreamId(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(), 0);
        await Db.HashSetAsync(ObservationKeys.Cur(Instance), "lastId", past.ToString());
        var before = await Store.ReadCursorAsync(Instance);
        var rev = await Db.HashGetAsync(ObservationKeys.Cur(Instance), "rev");

        (await Store.RepairAsync(Instance)).Should().BeTrue();

        (await Store.ReadCursorAsync(Instance)).Should().Be(before);
        before!.LastId.Should().Be(past);
        (await Db.HashGetAsync(ObservationKeys.Cur(Instance), "rev")).Should().Be(rev);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-id")]
    public async Task A_cursor_with_an_invalid_last_id_and_no_stream_is_repaired_so_appends_work_again(string? lastId)
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Db.KeyDeleteAsync(ObservationKeys.Stream(Instance));
        if (lastId is null) await Db.HashDeleteAsync(ObservationKeys.Cur(Instance), "lastId");
        else await Db.HashSetAsync(ObservationKeys.Cur(Instance), "lastId", lastId);
        var append = () => Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await append.Should().ThrowAsync<ObservationStoreCorruptionException>();

        (await Store.RepairAsync(Instance)).Should().BeTrue();

        (await Store.ReadCursorAsync(Instance))!.LastId.Should().Be(StreamId.Zero);
        var after = await Store.AppendAsync(Instance, A, [Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        after.Status.Should().Be(ObservationWriteStatus.Ok);
        after.Ids.Select(x => x.Q).Should().Equal(2);
        (await EntriesAsync()).Select(e => Field(e, "q")).Should().Equal("2");
    }

    [Fact]
    public async Task A_cursor_with_an_invalid_last_id_and_an_emptied_stream_takes_the_streams_last_id()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        var streamLast = StreamId.Parse((await EntriesAsync())[^1].Id!);
        await Db.StreamTrimAsync(ObservationKeys.Stream(Instance), 0);
        await Db.HashSetAsync(ObservationKeys.Cur(Instance), "lastId", "garbage");

        (await Store.RepairAsync(Instance)).Should().BeTrue();

        (await Store.ReadCursorAsync(Instance))!.LastId.Should().Be(streamLast);
        var after = await Store.AppendAsync(Instance, A, [Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        after.Status.Should().Be(ObservationWriteStatus.Ok);
        after.Ids[0].Id.Should().BeGreaterThan(streamLast);
    }

    [Fact]
    public async Task A_cursor_with_a_valid_last_id_and_no_stream_is_left_as_it_is()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Db.KeyDeleteAsync(ObservationKeys.Stream(Instance));
        var rev = await Db.HashGetAsync(ObservationKeys.Cur(Instance), "rev");

        (await Store.RepairAsync(Instance)).Should().BeTrue();

        (await Db.HashGetAsync(ObservationKeys.Cur(Instance), "rev")).Should().Be(rev);
    }

    [Fact]
    public async Task Repair_without_a_cursor_or_stream_does_nothing()
    {
        (await Store.RepairAsync(Instance)).Should().BeFalse();
        foreach (var key in ObservationKeys.All(Instance)) (await Db.KeyExistsAsync(key)).Should().BeFalse();

        await Db.StreamAddAsync(ObservationKeys.Stream(Instance), [new("g", "close"), new("s", A.ToString("N"))]);

        (await Store.RepairAsync(Instance)).Should().BeFalse();
        (await Db.KeyExistsAsync(ObservationKeys.Cur(Instance))).Should().BeFalse();
    }

    [Fact]
    public async Task Repair_of_a_cursor_holding_only_reservations_treats_it_as_absent_and_writes_nothing()
    {
        await Store.ReserveGenerationAsync(Instance, A);
        await Db.StreamAddAsync(ObservationKeys.Stream(Instance), [new("g", "close"), new("s", A.ToString("N"))]);
        var reserved = await Db.HashGetAllAsync(ObservationKeys.Cur(Instance));

        (await Store.RepairAsync(Instance)).Should().BeFalse();

        (await Db.HashGetAllAsync(ObservationKeys.Cur(Instance))).Should().BeEquivalentTo(reserved);
    }

    [Fact]
    public async Task Registering_an_instance_is_idempotent_and_counted()
    {
        var before = await Store.CountInstancesAsync();

        await Store.RegisterInstanceAsync(Instance);
        await Store.RegisterInstanceAsync(Instance);

        (await Store.CountInstancesAsync()).Should().Be(before + 1);
        (await Db.SetContainsAsync(ObservationKeys.Instances, Instance.ToString("N"))).Should().BeTrue();
    }
}
