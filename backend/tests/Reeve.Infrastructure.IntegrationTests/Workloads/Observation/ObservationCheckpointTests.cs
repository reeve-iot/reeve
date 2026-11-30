using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationCheckpointTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis)
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();

    [Fact]
    public async Task A_checkpoint_within_the_session_is_stored_as_given()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);

        var status = await Store.CheckpointAsync(Instance, A, q: 1, append.Ids[0].Id, complete: true, "{\"a\":1}", 8 * MiB);

        status.Should().Be(ObservationCheckpointStatus.Accepted);
        var checkpoint = (await Store.ReadCheckpointAsync(Instance))!;
        checkpoint.SessionId.Should().Be(A);
        checkpoint.Q.Should().Be(1);
        checkpoint.ResumeId.Should().Be(append.Ids[0].Id);
        checkpoint.Complete.Should().BeTrue();
        checkpoint.Json.Should().Be("{\"a\":1}");
        checkpoint.Bytes.Should().BePositive();
        checkpoint.ResumeId.Should().BeGreaterThanOrEqualTo(open.OpenId);
    }

    [Fact]
    public async Task A_checkpoint_never_moves_backwards_within_a_session()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        await Store.CheckpointAsync(Instance, A, q: 2, append.Ids[1].Id, complete: false, "{}", 8 * MiB);

        var status = await Store.CheckpointAsync(Instance, A, q: 1, append.Ids[0].Id, complete: true, "{}", 8 * MiB);

        status.Should().Be(ObservationCheckpointStatus.Older);
        (await Store.ReadCheckpointAsync(Instance))!.Q.Should().Be(2);
    }

    [Fact]
    public async Task A_checkpoint_at_the_same_sequence_number_replaces_the_previous_one()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await Store.CheckpointAsync(Instance, A, q: 1, append.Ids[0].Id, complete: false, "{\"v\":1}", 8 * MiB);

        var status = await Store.CheckpointAsync(Instance, A, q: 1, append.Ids[0].Id, complete: true, "{\"v\":2}", 8 * MiB);

        status.Should().Be(ObservationCheckpointStatus.Accepted);
        var checkpoint = (await Store.ReadCheckpointAsync(Instance))!;
        checkpoint.Json.Should().Be("{\"v\":2}");
        checkpoint.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task A_checkpoint_within_half_the_share_that_trimming_still_drops_is_reported_too_large()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);

        var status = await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, new string('x', 150), shareBytes: 300);

        status.Should().Be(ObservationCheckpointStatus.TooLarge);
        (await Store.ReadCheckpointAsync(Instance)).Should().BeNull();
    }

    [Fact]
    public async Task A_superseded_owner_cannot_overwrite_its_successors_checkpoint()
    {
        var openA = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.OpenAsync(Instance, B, null, "opt", force: true);

        var status = await Store.CheckpointAsync(Instance, A, q: 0, openA.OpenId, complete: true, "{}", 8 * MiB);

        status.Should().Be(ObservationCheckpointStatus.NotCurrent);
        (await Store.ReadCheckpointAsync(Instance)).Should().BeNull();
    }

    [Fact]
    public async Task A_checkpoint_after_a_clean_close_is_accepted_until_a_successor_opens()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 0);

        (await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, "{}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await Store.OpenAsync(Instance, B, null, "opt", force: false);
        (await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, "{}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.NotCurrent);
    }

    [Fact]
    public async Task A_resume_id_outside_the_session_is_refused()
    {
        var openA = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 0);
        var openB = await Store.OpenAsync(Instance, B, null, "opt", force: false);

        (await Store.CheckpointAsync(Instance, B, q: 0, openA.OpenId, complete: true, "{}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.ResumeOutOfRange);
        (await Store.CheckpointAsync(Instance, B, q: 0, new StreamId(openB.OpenId.Milliseconds + 60_000, 0), complete: true, "{}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.ResumeOutOfRange);
        (await Store.ReadCheckpointAsync(Instance)).Should().BeNull();
    }

    [Fact]
    public async Task A_checkpoint_larger_than_half_the_share_is_refused()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);

        var status = await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, new string('x', 600_000), MiB);

        status.Should().Be(ObservationCheckpointStatus.TooLarge);
        (await Store.ReadCheckpointAsync(Instance)).Should().BeNull();
    }

    [Fact]
    public async Task Forget_keeps_a_live_or_recently_closed_instance()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        (await Store.ForgetAsync(Instance, TimeSpan.Zero)).Should().BeFalse();

        await Store.CloseAsync(Instance, A, lastAssignedQ: 0);
        (await Store.ForgetAsync(Instance, TimeSpan.FromHours(1))).Should().BeFalse();
        (await Store.ReadCursorAsync(Instance)).Should().NotBeNull();
    }

    [Fact]
    public async Task Forget_deletes_every_key_of_a_dormant_instance()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, "{}", 8 * MiB);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 1);
        (await Db.KeyExistsAsync(ObservationKeys.All(Instance))).Should().Be(4);
        await Task.Delay(20);

        (await Store.ForgetAsync(Instance, TimeSpan.Zero)).Should().BeTrue();

        (await Db.KeyExistsAsync(ObservationKeys.All(Instance))).Should().Be(0);
    }

    [Fact]
    public async Task Forget_measures_dormancy_from_the_close_on_the_redis_clock()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 0);
        await Task.Delay(100);

        (await Store.ForgetAsync(Instance, TimeSpan.FromMinutes(1))).Should().BeFalse();
        (await Store.ForgetAsync(Instance, TimeSpan.FromMilliseconds(10))).Should().BeTrue();

        (await Db.KeyExistsAsync(ObservationKeys.All(Instance))).Should().Be(0);
    }

    [Fact]
    public async Task Forget_deletes_keys_orphaned_without_a_cursor()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await Db.KeyDeleteAsync(ObservationKeys.Cur(Instance));

        (await Store.ForgetAsync(Instance, TimeSpan.FromHours(24))).Should().BeTrue();

        (await Db.KeyExistsAsync(ObservationKeys.All(Instance))).Should().Be(0);
    }

    [Fact]
    public async Task A_partial_checkpoint_reads_as_absent()
    {
        await Db.HashSetAsync(ObservationKeys.Checkpoint(Instance), [new("s", A.ToString("N")), new("q", "3")]);

        (await Store.ReadCheckpointAsync(Instance)).Should().BeNull();
    }
}
