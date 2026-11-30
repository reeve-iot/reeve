using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.IntegrationTests.Workloads.Observation;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using StackExchange.Redis;
using static Reeve.Infrastructure.IntegrationTests.Workloads.CrossReplicaObservationHarness;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("RedisIntegration")]
public sealed class WorkloadCrossReplicaBudgetTests(RedisContainerFixture redis) : IAsyncLifetime
{
    private const long MiB = WorkloadObservationReplicationOptions.MiB;

    private const int BudgetDatabase = 11;

    private readonly CrossReplicaObservationHarness _harness = new(redis);
    private readonly List<IConnectionMultiplexer> _connections = [];
    private IConnectionMultiplexer _raw = null!;

    public async ValueTask InitializeAsync()
    {
        _raw = Owned(await redis.ConnectAsync());
        await _harness.InitializeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _harness.DisposeAsync();
        foreach (var connection in _connections) connection.Dispose();
    }

    [Fact]
    public async Task A_second_instance_halves_the_share_and_a_stream_converges_on_its_next_append_or_on_the_sweep()
    {
        var mux = Owned(await redis.ConnectAsync(BudgetDatabase));
        var db = mux.GetDatabase();
        using var probe = new ObservationMeterProbe();
        var busy = Guid.NewGuid();
        var busySession = Guid.NewGuid();
        var quiet = Guid.NewGuid();
        var options = new WorkloadObservationReplicationOptions
        {
            TotalBudgetBytes = 8 * MiB,
            PerStreamBudgetBytes = 64 * MiB,
            InstanceCountCacheSeconds = 60,
            HandoverGraceMilliseconds = 5_000,
        };
        var time = new SkippableTime();
        var store = new RedisObservationStore(mux, probe.Metrics, NullLogger<RedisObservationStore>.Instance);
        var shares = new ObservationShareProvider(ct => store.CountInstancesAsync(ct), Options.Create(options),
            time, probe.Metrics,
            NullLogger<ObservationShareProvider>.Instance);
        try
        {
            await EmptyAsync(mux);
            await db.StringSetAsync(ObservationKeys.Alive, "1", TimeSpan.FromMinutes(5));
            await store.RegisterInstanceAsync(busy);

            await shares.RefreshAsync(CancellationToken.None);
            var whole = await shares.GetShareAsync(CancellationToken.None);
            whole.Should().Be(options.TotalBudgetBytes, "one instance takes the whole budget");
            shares.Report.Instances.Should().Be(1);
            shares.Report.ShareBytes.Should().Be(whole);
            var filledBusy = await FillAsync(store, busy, busySession, whole);
            var filledQuiet = await FillAsync(store, quiet, Guid.NewGuid(), whole);
            filledBusy.Measured.Should().BeLessThanOrEqualTo(whole);
            filledQuiet.Measured.Should().BeLessThanOrEqualTo(whole);

            await store.RegisterInstanceAsync(quiet);
            time.Skip(TimeSpan.FromSeconds(options.InstanceCountCacheSeconds + 1));
            await shares.RefreshAsync(CancellationToken.None);
            var halved = await shares.GetShareAsync(CancellationToken.None);

            halved.Should().Be(whole / 2, "the budget is divided by the instances the set holds");
            shares.Report.Instances.Should().Be(2);
            shares.Report.ShareBytes.Should().Be(halved);
            (await MeasuredAsync(db, busy)).Should().BeGreaterThan(halved, "it was filled under the whole share");
            (await MeasuredAsync(db, quiet)).Should().BeGreaterThan(halved);

            var next = filledBusy.LastQ + 1;
            var appended = await store.AppendAsync(busy, busySession, [Data(next)], assignedQ: next, shareBytes: halved);

            appended.MeasuredBytes.Should().BeLessThanOrEqualTo(halved, "the append trims to the share it was given");
            (await MeasuredAsync(db, busy)).Should().BeLessThanOrEqualTo(halved);
            (await MeasuredAsync(db, quiet)).Should().BeGreaterThan(halved, "no append of its own has trimmed it yet");

            var sweeper = Sweeper(store, shares, options, time);
            await sweeper.SweepAsync(CancellationToken.None);

            sweeper.Trimmed.Should().BeGreaterThan(0);
            sweeper.Failures.Should().Be(0);
            (await MeasuredAsync(db, quiet)).Should().BeLessThanOrEqualTo(halved,
                "a stream nothing appends to converges on the sweep's pass");
            (await store.ReadInstanceSetAsync()).Should().BeEquivalentTo([busy, quiet]);
        }
        finally
        {
            await EmptyAsync(mux);
        }
    }

    [Fact]
    public async Task Every_follower_of_an_instance_Redis_lost_reports_one_restart_and_recovers_from_the_next_checkpoint()
    {
        var a = await _harness.StartReplicaAsync("replica-A");
        var b = await _harness.StartReplicaAsync("replica-B");
        var c = await _harness.StartReplicaAsync("replica-C");
        var session = await a.ConnectAsync();
        _harness.Device.Emit(6);
        await EventuallyAsync(() => b.Plugin.State.Count == 6 && c.Plugin.State.Count == 6,
            "both followers are mid-stream when Redis loses the instance");

        a.Outage.Broken = true;
        await _raw.GetDatabase().KeyDeleteAsync(ObservationKeys.All(_harness.Instance));
        await _raw.GetDatabase().SetRemoveAsync(ObservationKeys.Instances, _harness.Instance.ToString("N"));
        await EventuallyAsync(() => Restarts(b) == 1 && Restarts(c) == 1, "every follower reported the restart");
        a.Outage.Broken = false;

        await EventuallyAsync(async () => (await _harness.Store.ReadCursorAsync(_harness.Instance))?.SessionId == session.SessionId,
            "the owner re-opened, because presence still names its session");
        (await a.Registry.GetSessionAsync(_harness.Instance))!.SessionId.Should().Be(session.SessionId);
        _harness.Device.Emit(4);
        await EventuallyAsync(() => b.Plugin.State.Count == 10 && c.Plugin.State.Count == 10,
            "both followers read the re-opened chain");
        await EventuallyAsync(() => Complete(b) && Complete(c), "the owner's next checkpoint made both followers whole");

        foreach (var follower in new[] { b, c })
        {
            Restarts(follower).Should().Be(1, "one episode is reported once; it was called {0}",
                string.Join(",", follower.Plugin.Calls));
            follower.Plugin.Calls.Should().Contain(call => call.StartsWith("restore:", StringComparison.Ordinal),
                "a chain that broke under a rewound follower is closed by a checkpoint and nothing else");
            follower.Plugin.State.Should().Equal(Frames(1, 10));
            follower.Plugin.Duplicates.Should().BeEmpty("it was called {0}", string.Join(",", follower.Plugin.Calls));
        }

        (await _harness.OpensAsync()).Should().ContainSingle().Which.Should().Be($"open:{session.Tag}",
            "the stream Redis lost was started again by the owner it still names");
        _harness.AllPlugins().Should().NotBeEmpty().And.OnlyContain(p => p.MaxConcurrent == 1);
    }

    [Fact]
    public async Task A_Redis_out_of_memory_pauses_the_owner_and_a_checkpoint_makes_the_followers_whole_again()
    {
        var a = await _harness.StartReplicaAsync("replica-A");
        var b = await _harness.StartReplicaAsync("replica-B");
        var c = await _harness.StartReplicaAsync("replica-C");
        var admin = Owned(await AdminAsync());
        var server = admin.GetServer(admin.GetEndPoints()[0]);
        var maxMemory = (string)(await server.ConfigGetAsync("maxmemory")).Single().Value!;
        var policy = (string)(await server.ConfigGetAsync("maxmemory-policy")).Single().Value!;
        var session = await a.ConnectAsync();
        _harness.Device.Emit(3);
        await EventuallyAsync(() => b.Plugin.State.Count == 3 && c.Plugin.State.Count == 3, "the followers hold the first frames");
        var backplane = await BackplaneAsync();

        try
        {
            await server.ConfigSetAsync("maxmemory-policy", "noeviction");
            var refused = await RejectedCallsAsync(server, "xadd");
            await server.ConfigSetAsync("maxmemory",
                Math.Max(1, await UsedMemoryAsync(server) / 2).ToString(CultureInfo.InvariantCulture));
            _harness.Device.Emit(4);
            await EventuallyAsync(async () => await RejectedCallsAsync(server, "xadd") >= refused + 2,
                "the append was refused and refused again on the writer's retry");

            (await backplane.CarriesANudgeAsync()).Should().BeTrue();
            (await a.Registry.GetSessionAsync(_harness.Instance))!.SessionId.Should().Be(session.SessionId,
                "presence still names the owner, so the session machinery runs on");

            _harness.Device.Emit(3);
            await EventuallyAsync(() => _harness.Device.Acked == 10, "ingestion is untouched by what Redis refuses");
            await EventuallyAsync(() => a.Plugin.State.Count == 10, "the owner's plugin applied every frame");
            a.Plugin.State.Should().Equal(Frames(1, 10), "the owner's plugin sees every frame whatever Redis does");

            await server.ConfigSetAsync("maxmemory", maxMemory);
            await EventuallyAsync(async () => await PausedFieldAsync() == ObservationMetrics.OomReason,
                "the heartbeat says why it is paused once Redis takes writes again");
            await EventuallyAsync(() => OwnerPaused(b) && OwnerPaused(c), "both followers read the owner as paused");
        }
        finally
        {
            await server.ConfigSetAsync("maxmemory", maxMemory);
            await server.ConfigSetAsync("maxmemory-policy", policy);
        }

        await EventuallyAsync(async () => await PausedFieldAsync() == string.Empty, "the writer resumed and said so");
        _harness.Device.Emit(2);
        await EventuallyAsync(() => Paused(b) > 0 && Paused(c) > 0, "the paused markers reached both followers");
        await EventuallyAsync(() => b.Plugin.State.Count == 12 && c.Plugin.State.Count == 12,
            "a checkpoint gave the followers back what the pause dropped");

        a.Plugin.State.Should().Equal(Frames(1, 12));
        foreach (var follower in new[] { b, c })
        {
            follower.Plugin.State.Should().Equal(Frames(1, 12));
            follower.Plugin.Calls.Should().Contain(call => call.StartsWith("restore:", StringComparison.Ordinal));
            follower.Plugin.Duplicates.Should().BeEmpty("it was called {0}", string.Join(",", follower.Plugin.Calls));
        }

        (await _harness.ChainAsync()).Should().Contain(entry => entry.StartsWith("paused:", StringComparison.Ordinal),
            "what the pause dropped is on the chain as a marker, not as a hole");
    }

    private readonly record struct Filled(long LastQ, long Measured);

    private static int Restarts(Replica replica) =>
        replica.Plugin.Gaps.Count(gap => gap == ObservationGapReason.RedisRestarted);

    private static int Paused(Replica replica) =>
        replica.Plugin.Gaps.Count(gap => gap == ObservationGapReason.WriterPaused);

    private bool Complete(Replica replica) => replica.Readers.Find(_harness.Instance)?.Complete == true;

    private bool OwnerPaused(Replica replica) =>
        replica.Readers.Find(_harness.Instance)?.LastCursor?.Paused == ObservationMetrics.OomReason;

    private async Task<string?> PausedFieldAsync() =>
        (string?)await _raw.GetDatabase().HashGetAsync(ObservationKeys.Cur(_harness.Instance), "paused");

    private static ObservationEntry Data(long q, int payloadBytes = 64 * 1024) =>
        new(q, Kind, $"m{q}", 1_726_531_200_000 + q, ObservationDrop.None,
            Encoding.UTF8.GetBytes(new string('x', payloadBytes)));

    private static async Task<Filled> FillAsync(RedisObservationStore store, Guid instanceId, Guid sessionId, long share)
    {
        await store.OpenAsync(instanceId, sessionId, null, "opt", force: false);
        long q = 0;
        long measured = 0;
        for (var batch = 0; batch < 200 && measured < share / 4 * 3; batch++)
        {
            var entries = Enumerable.Range(0, 8).Select(_ => Data(++q)).ToList();
            measured = (await store.AppendAsync(instanceId, sessionId, entries, assignedQ: q, shareBytes: share)).MeasuredBytes;
        }

        return new Filled(q, measured);
    }

    private static ObservationSweeper Sweeper(RedisObservationStore store, ObservationShareProvider shares,
        WorkloadObservationReplicationOptions options, TimeProvider time)
    {
        var mode = ObservationReplicationTestMode.Create(true);
        return new ObservationSweeper(mode, store, shares, Substitute.For<IWorkloadSessionRegistry>(),
            Options.Create(options), time, ObservationTestTelemetry.Metrics(), NullLogger<ObservationSweeper>.Instance);
    }

    private static async Task<long> MeasuredAsync(IDatabase db, Guid instanceId)
    {
        var stream = await db.ExecuteAsync("MEMORY", "USAGE", (string)ObservationKeys.Stream(instanceId)!, "SAMPLES", "0");
        var checkpoint = await db.HashGetAsync(ObservationKeys.Checkpoint(instanceId), "bytes");
        return (stream.IsNull ? 0 : (long)stream) + (checkpoint.IsNull ? 0 : (long)checkpoint);
    }

    private static async Task EmptyAsync(IConnectionMultiplexer mux)
    {
        var db = mux.GetDatabase();
        var keys = new List<RedisKey>();
        await foreach (var key in mux.GetServer(mux.GetEndPoints()[0]).KeysAsync(db.Database, "reeve:workload:obs:*", 1000))
            keys.Add(key);
        if (keys.Count > 0) await db.KeyDeleteAsync([.. keys]);
    }

    private async Task<Backplane> BackplaneAsync()
    {
        var backplane = new Backplane(_raw.GetSubscriber(), RedisChannel.Literal($"reeve:test:backplane:{Guid.NewGuid():N}"));
        await backplane.SubscribeAsync();
        return backplane;
    }

    private async Task<IConnectionMultiplexer> AdminAsync()
    {
        var config = ConfigurationOptions.Parse(redis.ConnectionString);
        config.AllowAdmin = true;
        config.AbortOnConnectFail = false;
        return await ConnectionMultiplexer.ConnectAsync(config);
    }

    private static async Task<long> UsedMemoryAsync(IServer server) =>
        long.Parse((await server.InfoAsync("memory")).SelectMany(g => g).First(p => p.Key == "used_memory").Value,
            CultureInfo.InvariantCulture);

    private static async Task<long> RejectedCallsAsync(IServer server, string command)
    {
        var stats = (await server.InfoAsync("commandstats")).SelectMany(g => g)
            .FirstOrDefault(p => p.Key == $"cmdstat_{command}").Value;
        var rejected = stats?.Split(',').Select(part => part.Split('=')).FirstOrDefault(kv => kv[0] == "rejected_calls");
        return rejected is null ? 0 : long.Parse(rejected[1], CultureInfo.InvariantCulture);
    }

    private T Owned<T>(T connection) where T : IConnectionMultiplexer
    {
        _connections.Add(connection);
        return connection;
    }

    private sealed class Backplane(ISubscriber subscriber, RedisChannel channel)
    {
        private TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SubscribeAsync() => subscriber.SubscribeAsync(channel, (_, _) => _arrived.TrySetResult());

        public async Task<bool> CarriesANudgeAsync()
        {
            _arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            (await subscriber.PublishAsync(channel, "nudge")).Should().BePositive("the publish found its subscriber");
            await _arrived.Task.WaitAsync(Deadline);
            return true;
        }
    }
}
