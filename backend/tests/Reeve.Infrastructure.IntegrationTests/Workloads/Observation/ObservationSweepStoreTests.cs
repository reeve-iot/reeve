using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationSweepStoreTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis)
{
    private static readonly Guid A = Guid.NewGuid();

    protected override int? OwnDatabase => 10;

    [Fact]
    public async Task A_scan_finds_a_cursor_with_the_opt_its_open_recorded()
    {
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);

        var scanned = (await Store.ScanCursorsAsync()).Instances;

        var mine = scanned.Should().ContainSingle(s => s.InstanceId == Instance).Subject;
        mine.Opt.Should().Be("opt-hash");
        mine.Session.Should().Be(A);
        mine.Closed.Should().BeFalse();
        mine.ClosedAt.Should().BeNull();
    }

    [Fact]
    public async Task A_scan_reports_a_closed_cursor_with_the_time_redis_closed_it()
    {
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 1);

        var mine = (await Store.ScanCursorsAsync()).Instances.Single(s => s.InstanceId == Instance);

        mine.Closed.Should().BeTrue();
        mine.ClosedAt.Should().NotBeNull();
        mine.ClosedAt!.Value.ToUnixTimeMilliseconds().Should().Be((await Store.ReadCursorAsync(Instance))!.ClosedAt!.Value
            .ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task A_scan_passes_over_the_other_keys_of_the_same_instance()
    {
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await Store.CheckpointAsync(Instance, A, q: 1, (await Store.ReadCursorAsync(Instance))!.LastId, complete: true,
            "{}", shareBytes: 8 * MiB);
        var decoy = (RedisKey)$"reeve:workload:obs:not-an-instance:cur";
        await Db.HashSetAsync(decoy, "opt", "opt-hash");

        try
        {
            var scanned = (await Store.ScanCursorsAsync()).Instances;

            scanned.Where(s => s.InstanceId == Instance).Should().HaveCount(1);
            scanned.Should().NotContain(s => s.InstanceId == Guid.Empty);
        }
        finally
        {
            await Db.KeyDeleteAsync(decoy);
        }
    }

    [Fact]
    public async Task A_scan_pages_through_several_hundred_instances_without_loss()
    {
        var many = Enumerable.Range(0, 400).Select(_ => Guid.NewGuid()).ToList();
        var batch = Db.CreateBatch();
        var writes = many.Select(id => batch.HashSetAsync(ObservationKeys.Cur(id),
            [new("s", id.ToString("N")), new("opt", "opt-hash"), new("lastId", "0-0"), new("openId", "0-0")])).ToList();
        batch.Execute();
        await Task.WhenAll(writes);

        try
        {
            var scanned = (await Store.ScanCursorsAsync()).Instances;

            scanned.Select(s => s.InstanceId).Should().BeEquivalentTo(many);
        }
        finally
        {
            await Db.KeyDeleteAsync(many.Select(ObservationKeys.Cur).ToArray());
        }
    }

    [Fact]
    public async Task A_scan_finds_a_cursor_that_holds_only_reservations()
    {
        var gen = await Store.ReserveGenerationAsync(Instance, A);

        var mine = (await Store.ScanCursorsAsync()).Instances.Should().ContainSingle(s => s.InstanceId == Instance).Subject;

        mine.Session.Should().Be(Guid.Empty);
        mine.ReservedAt.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(gen));
    }

    [Fact]
    public async Task A_scan_reports_keys_whose_cursor_is_gone_as_orphans()
    {
        var orphan = Guid.NewGuid();
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await Db.StreamAddAsync(ObservationKeys.Stream(orphan), "f", "v");
        await Db.HashSetAsync(ObservationKeys.Checkpoint(orphan), "bytes", 1);

        var scan = await Store.ScanCursorsAsync();

        scan.Orphans.Should().BeEquivalentTo([orphan]);
        scan.Instances.Should().ContainSingle().Which.InstanceId.Should().Be(Instance);
    }

    [Fact]
    public async Task A_scan_of_every_endpoint_says_it_is_complete()
    {
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);

        (await Store.ScanCursorsAsync()).Complete.Should().BeTrue();
    }

    [Fact]
    public async Task A_scan_that_could_not_reach_an_endpoint_says_it_is_incomplete()
    {
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);
        var partial = Owned(await ConnectionMultiplexer.ConnectAsync(Configuration("127.0.0.1:1")));
        var store = new RedisObservationStore(partial, ObservationTestTelemetry.Metrics(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RedisObservationStore>.Instance);

        var scan = await store.ScanCursorsAsync();

        scan.Instances.Should().Contain(s => s.InstanceId == Instance, "the endpoint it could reach was scanned");
        scan.Complete.Should().BeFalse("a cursor may live on the endpoint it could not reach");
    }

    [Fact]
    public async Task Only_members_whose_cursor_is_gone_are_reported_without_one()
    {
        var gone = Guid.NewGuid();
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);

        (await Store.WithoutCursorAsync([Instance, gone])).Should().BeEquivalentTo([gone]);
    }

    [Fact]
    public async Task Extending_the_alive_key_never_creates_it()
    {
        (await Store.ExtendAliveAsync(TimeSpan.FromSeconds(120))).Should().BeFalse();

        (await Db.KeyExistsAsync(ObservationKeys.Alive)).Should().BeFalse("only the sweep may decide that a gap is over");
    }

    [Fact]
    public async Task Extending_the_alive_key_raises_the_lifetime_it_found()
    {
        await Db.StringSetAsync(ObservationKeys.Alive, "1", TimeSpan.FromSeconds(5));

        (await Store.ExtendAliveAsync(TimeSpan.FromSeconds(600))).Should().BeTrue();

        (await Db.KeyTimeToLiveAsync(ObservationKeys.Alive)).Should().BeGreaterThan(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task The_alive_key_is_created_once_and_with_a_lifetime()
    {
        (await Store.CreateAliveAsync(TimeSpan.FromSeconds(120))).Should().BeTrue();
        (await Store.CreateAliveAsync(TimeSpan.FromSeconds(120))).Should().BeFalse("it already exists");

        (await Db.KeyTimeToLiveAsync(ObservationKeys.Alive)).Should().NotBeNull();
    }

    [Fact]
    public async Task The_instance_set_round_trips()
    {
        var other = Guid.NewGuid();
        await Store.RegisterInstanceAsync(Instance);
        await Store.RegisterInstanceAsync(other);

        try
        {
            (await Store.ReadInstanceSetAsync()).Should().Contain([Instance, other]);

            await Store.RemoveInstanceAsync(other);

            var after = await Store.ReadInstanceSetAsync();
            after.Should().Contain(Instance);
            after.Should().NotContain(other);
        }
        finally
        {
            await Db.SetRemoveAsync(ObservationKeys.Instances, other.ToString("N"));
        }
    }

    [Fact]
    public async Task A_member_that_is_not_an_instance_id_is_left_out_of_the_set_read()
    {
        await Db.SetAddAsync(ObservationKeys.Instances, "not-an-instance");
        await Store.RegisterInstanceAsync(Instance);

        try
        {
            (await Store.ReadInstanceSetAsync()).Should().Contain(Instance).And.NotContain(Guid.Empty);
        }
        finally
        {
            await Db.SetRemoveAsync(ObservationKeys.Instances, "not-an-instance");
        }
    }
}
