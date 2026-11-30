using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationTrimBoundsTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis)
{
    private static readonly Guid A = Guid.NewGuid();

    [Theory]
    [InlineData(150, 64)]
    [InlineData(64 * 1024, 4)]
    [InlineData(1024 * 1024, 1)]
    public async Task Stream_and_checkpoint_stay_within_the_share_after_every_append(int payloadBytes, int perBatch)
    {
        var share = 2 * MiB;
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        long q = 0;

        for (var batch = 0; batch < 40; batch++)
        {
            var entries = Enumerable.Range(0, perBatch).Select(_ => Data(++q, payloadBytes)).ToList();
            var result = await Store.AppendAsync(Instance, A, entries, assignedQ: q, shareBytes: share);

            result.MeasuredBytes.Should().BeLessThanOrEqualTo(share);
            (await MeasuredBytesAsync()).Should().BeLessThanOrEqualTo(share);
        }

        (await Db.StreamLengthAsync(ObservationKeys.Stream(Instance))).Should().BePositive();
    }

    [Fact]
    public async Task Small_entries_keep_a_full_stream_near_its_share_rather_than_halving_it()
    {
        var share = 2 * MiB;
        var floor = share - 64 * 1024;
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        long q = 0;
        var full = false;
        var checkedAppends = 0;

        for (var batch = 0; batch < 600; batch++)
        {
            var entries = Enumerable.Range(0, 64).Select(_ => Data(++q, 150)).ToList();
            var result = await Store.AppendAsync(Instance, A, entries, assignedQ: q, shareBytes: share);

            result.MeasuredBytes.Should().BeLessThanOrEqualTo(share);
            if (full)
            {
                result.MeasuredBytes.Should().BeGreaterThanOrEqualTo(floor, "batch {0} must not trim far below the share", batch);
                checkedAppends++;
            }
            else
            {
                full = result.MeasuredBytes > floor;
            }
        }

        checkedAppends.Should().BeGreaterThan(300);
    }

    [Fact]
    public async Task A_single_entry_larger_than_the_share_empties_the_stream_and_returns()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);

        var result = await Store.AppendAsync(Instance, A, [Data(1, 2 * 1024 * 1024)], assignedQ: 1, shareBytes: MiB);

        result.Status.Should().Be(ObservationWriteStatus.Ok);
        (await Db.StreamLengthAsync(ObservationKeys.Stream(Instance))).Should().Be(0);
        (await Store.ReadCursorAsync(Instance))!.LastQ.Should().Be(1);
    }

    [Fact]
    public async Task A_shrinking_share_converges_on_the_next_trim()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        long q = 0;
        for (var batch = 0; batch < 60; batch++)
            await Store.AppendAsync(Instance, A, [Data(++q, 64 * 1024)], assignedQ: q, shareBytes: 4 * MiB);
        (await MeasuredBytesAsync()).Should().BeGreaterThan(MiB);

        var measured = await Store.TrimAsync(Instance, MiB);

        measured.Should().BeLessThanOrEqualTo(MiB);
        (await MeasuredBytesAsync()).Should().BeLessThanOrEqualTo(MiB);
    }

    [Fact]
    public async Task A_checkpoint_that_no_longer_fits_a_shrunken_share_is_deleted()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        (await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, new string('x', 1_500_000), 4 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);

        await Store.TrimAsync(Instance, MiB);

        (await Store.ReadCheckpointAsync(Instance)).Should().BeNull();
        (await MeasuredBytesAsync()).Should().BeLessThanOrEqualTo(MiB);
    }

    [Fact]
    public async Task A_checkpoint_over_a_shrunken_share_is_dropped_before_any_history()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, Enumerable.Range(1, 10).Select(q => Data(q)).ToList(), assignedQ: 10, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, new string('x', 1_500_000), 4 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);

        await Store.TrimAsync(Instance, MiB);

        (await Store.ReadCheckpointAsync(Instance)).Should().BeNull();
        (await EntriesAsync()).Should().HaveCount(11);
    }

    [Fact]
    public async Task Trimming_an_instance_with_no_keys_creates_nothing()
    {
        (await Store.TrimAsync(Instance, MiB)).Should().Be(0);

        (await Db.KeyExistsAsync(ObservationKeys.All(Instance))).Should().Be(0);
    }

    [Fact]
    public async Task A_checkpoint_that_fits_alone_but_not_beside_an_empty_stream_is_deleted()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        (await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, new string('x', 100_000), 4 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        var share = (await Store.ReadCheckpointAsync(Instance))!.Bytes + 1;

        var measured = await Store.TrimAsync(Instance, share);

        (await Store.ReadCheckpointAsync(Instance)).Should().BeNull();
        (await Db.StreamLengthAsync(ObservationKeys.Stream(Instance))).Should().Be(0);
        measured.Should().BeLessThanOrEqualTo(share);
        (await MeasuredBytesAsync()).Should().BeLessThanOrEqualTo(share);
    }
}
