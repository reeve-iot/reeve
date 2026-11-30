using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Api.Services;
using Reeve.Application.Abstractions;
using StackExchange.Redis;

namespace Reeve.Api.Tests.Automations;

public sealed class RedisWorkflowWatcherRegistryTests
{
    private const string IndexKey = "reeve:workflow-watchers:index";
    private readonly Guid _workflowId = Guid.NewGuid();
    private readonly FakeRedis _redis = new();
    private readonly PeerNetwork _network = new();

    [Fact]
    public async Task A_join_on_replica_B_reaches_replica_A_through_the_bus_hint_and_a_leave_removes_it()
    {
        using var a = NewReplica();
        using var b = NewReplica();
        _network.Mode = Delivery.Hold;

        await b.Registry.AddAsync(_workflowId, "tab-1");

        b.Registry.HasWatchers(_workflowId).Should().BeTrue("the joining replica applies its own change at once");
        a.Registry.HasWatchers(_workflowId).Should().BeFalse("a peer learns only from the hint, with no Redis read per event");
        await _network.DeliverHeldAsync();
        a.Registry.HasWatchers(_workflowId).Should().BeTrue();

        await b.Registry.RemoveAsync(_workflowId, "tab-1");
        await _network.DeliverHeldAsync();
        a.Registry.HasWatchers(_workflowId).Should().BeFalse();
        b.Registry.HasWatchers(_workflowId).Should().BeFalse();
    }

    [Fact]
    public async Task A_leave_keeps_the_workflow_watched_while_another_connection_remains()
    {
        using var a = NewReplica();
        using var b = NewReplica();
        await b.Registry.AddAsync(_workflowId, "tab-1");
        await b.Registry.AddAsync(_workflowId, "tab-2");

        await b.Registry.RemoveAsync(_workflowId, "tab-1");

        a.Registry.HasWatchers(_workflowId).Should().BeTrue();
        await b.Registry.RemoveAsync(_workflowId, "tab-2");
        a.Registry.HasWatchers(_workflowId).Should().BeFalse();
    }

    [Fact]
    public async Task A_lost_join_hint_is_healed_by_the_next_refresh_from_the_shared_index()
    {
        using var a = NewReplica();
        using var b = NewReplica();
        _network.Mode = Delivery.Drop;
        await b.Registry.AddAsync(_workflowId, "tab-1");
        a.Registry.HasWatchers(_workflowId).Should().BeFalse();

        await a.Registry.RefreshAsync(CancellationToken.None);

        a.Registry.HasWatchers(_workflowId).Should().BeTrue();
    }

    [Fact]
    public async Task A_disconnect_without_leave_is_cleaned_on_a_peer_at_its_next_refresh_when_the_hint_is_lost()
    {
        using var a = NewReplica();
        using var b = NewReplica();
        await b.Registry.AddAsync(_workflowId, "tab-1");
        await b.Registry.AddAsync(Guid.NewGuid(), "tab-1");
        a.Registry.HasWatchers(_workflowId).Should().BeTrue();
        _network.Mode = Delivery.Drop;

        await b.Registry.RemoveConnectionAsync("tab-1");

        a.Registry.HasWatchers(_workflowId).Should().BeTrue("the hint was lost, so the peer still holds the old view");
        b.Registry.HasWatchers(_workflowId).Should().BeFalse();
        await a.Registry.RefreshAsync(CancellationToken.None);
        a.Registry.HasWatchers(_workflowId).Should().BeFalse();
    }

    [Fact]
    public async Task A_disconnect_without_leave_removes_every_workflow_of_the_connection_on_peers_through_hints()
    {
        using var a = NewReplica();
        using var b = NewReplica();
        var second = Guid.NewGuid();
        await b.Registry.AddAsync(_workflowId, "tab-1");
        await b.Registry.AddAsync(second, "tab-1");

        await b.Registry.RemoveConnectionAsync("tab-1");

        a.Registry.HasWatchers(_workflowId).Should().BeFalse();
        a.Registry.HasWatchers(second).Should().BeFalse();
    }

    [Fact]
    public async Task A_lease_that_expired_without_a_renewal_is_dropped_by_the_refresh()
    {
        using var a = NewReplica();
        var crashed = $"{_workflowId:N}|tab-on-a-dead-replica";
        _redis.Seed(IndexKey, crashed, DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds());
        var live = Guid.NewGuid();
        _redis.Seed(IndexKey, $"{live:N}|tab-on-a-live-replica", DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());

        await a.Registry.RefreshAsync(CancellationToken.None);

        a.Registry.HasWatchers(_workflowId).Should().BeFalse();
        a.Registry.HasWatchers(live).Should().BeTrue();
        _redis.Members(IndexKey).Should().NotContain(crashed);
    }

    [Fact]
    public async Task A_refresh_renews_the_lease_of_connections_this_replica_holds()
    {
        using var a = NewReplica();
        await a.Registry.AddAsync(_workflowId, "tab-1");
        var member = $"{_workflowId:N}|tab-1";
        _redis.Seed(IndexKey, member, DateTimeOffset.UtcNow.AddSeconds(5).ToUnixTimeMilliseconds());

        await a.Registry.RefreshAsync(CancellationToken.None);

        _redis.Score(IndexKey, member).Should().BeGreaterThan(DateTimeOffset.UtcNow.AddSeconds(60).ToUnixTimeMilliseconds());
        a.Registry.HasWatchers(_workflowId).Should().BeTrue();
    }

    [Fact]
    public async Task A_refresh_running_during_a_local_join_does_not_drop_the_join()
    {
        using var a = NewReplica();
        var read = _redis.HoldNextIndexRead();
        var refresh = a.Registry.RefreshAsync(CancellationToken.None);
        await read.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await a.Registry.AddAsync(_workflowId, "tab-1");
        read.Release.SetResult();
        await refresh;

        a.Registry.HasWatchers(_workflowId).Should().BeTrue();
    }

    [Fact]
    public async Task A_refresh_running_during_a_peer_join_hint_does_not_drop_the_join()
    {
        using var a = NewReplica();
        using var b = NewReplica();
        var read = _redis.HoldNextIndexRead();
        var refresh = a.Registry.RefreshAsync(CancellationToken.None);
        await read.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await b.Registry.AddAsync(_workflowId, "tab-1");
        read.Release.SetResult();
        await refresh;

        a.Registry.HasWatchers(_workflowId).Should().BeTrue();
    }

    [Fact]
    public async Task A_refresh_running_during_a_peer_leave_hint_does_not_bring_the_watcher_back()
    {
        using var a = NewReplica();
        using var b = NewReplica();
        await b.Registry.AddAsync(_workflowId, "tab-1");
        var read = _redis.HoldNextIndexRead();
        var refresh = a.Registry.RefreshAsync(CancellationToken.None);
        await read.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await b.Registry.RemoveAsync(_workflowId, "tab-1");
        read.Release.SetResult();
        await refresh;

        a.Registry.HasWatchers(_workflowId).Should().BeFalse();
    }

    [Fact]
    public async Task A_restarted_replica_learns_the_remote_watchers_when_the_bus_reconnects()
    {
        using var b = NewReplica();
        await b.Registry.AddAsync(_workflowId, "tab-1");

        using var restarted = NewReplica();
        restarted.Registry.HasWatchers(_workflowId).Should().BeFalse("it missed the hint published before it subscribed");
        await restarted.Bus.ReconnectAsync();

        restarted.Registry.HasWatchers(_workflowId).Should().BeTrue();
    }

    [Fact]
    public async Task A_restarted_replica_learns_the_remote_watchers_when_the_lease_service_starts()
    {
        using var b = NewReplica();
        await b.Registry.AddAsync(_workflowId, "tab-1");
        using var restarted = NewReplica();
        var clock = new TimerSignalTimeProvider();
        using var service = new WorkflowWatcherLeaseService(restarted.Registry, NullLogger<WorkflowWatcherLeaseService>.Instance, clock);

        await service.StartAsync(CancellationToken.None);
        await clock.TimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

        restarted.Registry.HasWatchers(_workflowId).Should().BeTrue("the refresh at start precedes the first 30 s tick");
        await service.StopAsync(CancellationToken.None);
    }


    [Fact]
    public async Task A_second_refresh_finishing_first_does_not_drop_the_peer_join_the_first_refresh_still_needs()
    {
        using var a = NewReplica();
        using var b = NewReplica();
        var read = _redis.HoldNextIndexRead();
        var refresh1 = a.Registry.RefreshAsync(CancellationToken.None);
        await read.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await b.Registry.AddAsync(_workflowId, "tab-1");
        var refresh2 = a.Registry.RefreshAsync(CancellationToken.None);
        read.Release.SetResult();
        await refresh1;
        await refresh2;

        a.Registry.HasWatchers(_workflowId).Should().BeTrue("the first refresh read the index before the join and relies on the hint replay");
    }

    [Fact]
    public async Task A_second_refresh_finishing_first_does_not_drop_a_local_join_the_first_refresh_still_needs()
    {
        using var a = NewReplica();
        var read = _redis.HoldNextIndexRead();
        var refresh1 = a.Registry.RefreshAsync(CancellationToken.None);
        await read.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await a.Registry.AddAsync(_workflowId, "tab-1");
        var refresh2 = a.Registry.RefreshAsync(CancellationToken.None);
        read.Release.SetResult();
        await refresh1;
        await refresh2;

        a.Registry.HasWatchers(_workflowId).Should().BeTrue("the first refresh read the index before the join and relies on the change replay");
    }

    [Fact]
    public async Task A_second_refresh_finishing_first_does_not_bring_back_a_watcher_a_peer_hint_removed()
    {
        using var a = NewReplica();
        using var b = NewReplica();
        await b.Registry.AddAsync(_workflowId, "tab-1");
        var read = _redis.HoldNextIndexRead();
        var refresh1 = a.Registry.RefreshAsync(CancellationToken.None);
        await read.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await b.Registry.RemoveAsync(_workflowId, "tab-1");
        var refresh2 = a.Registry.RefreshAsync(CancellationToken.None);
        read.Release.SetResult();
        await refresh1;
        await refresh2;

        a.Registry.HasWatchers(_workflowId).Should().BeFalse("the first refresh read the watcher before the leave and relies on the hint replay");
    }

    private Replica NewReplica() => new(_redis, _network);

    private sealed class Replica : IDisposable
    {
        public Replica(FakeRedis redis, PeerNetwork network)
        {
            Bus = network.CreateBus();
            Registry = new RedisWorkflowWatcherRegistry(redis.Multiplexer, Bus);
        }

        public PeerBus Bus { get; }
        public RedisWorkflowWatcherRegistry Registry { get; }
        public void Dispose() => Registry.Dispose();
    }

    private enum Delivery { Deliver, Hold, Drop }

    private sealed class PeerNetwork
    {
        private readonly List<PeerBus> _buses = new();
        private readonly Queue<(PeerBus Origin, string Channel, object? Payload)> _held = new();
        public Delivery Mode { get; set; } = Delivery.Deliver;

        public PeerBus CreateBus()
        {
            var bus = new PeerBus(this);
            _buses.Add(bus);
            return bus;
        }

        public async Task PublishAsync(PeerBus origin, string channel, object? payload)
        {
            if (Mode == Delivery.Drop) return;
            if (Mode == Delivery.Hold) { _held.Enqueue((origin, channel, payload)); return; }
            await DeliverAsync(origin, channel, payload);
        }

        public async Task DeliverHeldAsync()
        {
            while (_held.TryDequeue(out var message))
                await DeliverAsync(message.Origin, message.Channel, message.Payload);
        }

        private async Task DeliverAsync(PeerBus origin, string channel, object? payload)
        {
            foreach (var bus in _buses.Where(bus => bus != origin).ToArray())
                await bus.HandleAsync(channel, payload);
        }
    }

    private sealed class PeerBus(PeerNetwork network) : IClusterBus
    {
        private readonly List<(string Channel, Func<object?, Task> Handler)> _handlers = new();
        private readonly List<Func<CancellationToken, Task>> _reconcilers = new();

        public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
            network.PublishAsync(this, channel, payload);

        public Task<long> PublishCountedAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IDisposable Subscribe<T>(string channel, Func<T, CancellationToken, Task> handler,
            Func<CancellationToken, Task>? onReconcile = null)
        {
            _handlers.Add((channel, payload => handler((T)payload!, CancellationToken.None)));
            if (onReconcile is not null) _reconcilers.Add(onReconcile);
            return Substitute.For<IDisposable>();
        }

        public async Task HandleAsync(string channel, object? payload)
        {
            foreach (var (name, handler) in _handlers.ToArray())
                if (name == channel) await handler(payload);
        }

        public async Task ReconnectAsync()
        {
            foreach (var reconcile in _reconcilers.ToArray()) await reconcile(CancellationToken.None);
        }
    }

    private sealed class IndexRead
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class FakeRedis
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, Dictionary<string, double>> _sets = new();
        private IndexRead? _hold;

        public FakeRedis()
        {
            var database = Substitute.For<IDatabase>();
            database.SortedSetAddAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<double>(), Arg.Any<SortedSetWhen>(), Arg.Any<CommandFlags>())
                .Returns(call => Task.FromResult(Store(call.ArgAt<RedisKey>(0).ToString(), call.ArgAt<RedisValue>(1).ToString(), call.ArgAt<double>(2))));
            database.SortedSetRemoveAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<CommandFlags>())
                .Returns(call => Task.FromResult(Remove(call.ArgAt<RedisKey>(0).ToString(), call.ArgAt<RedisValue>(1).ToString())));
            database.SortedSetRemoveRangeByScoreAsync(Arg.Any<RedisKey>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<Exclude>(), Arg.Any<CommandFlags>())
                .Returns(call => Task.FromResult(RemoveRange(call.ArgAt<RedisKey>(0).ToString(), call.ArgAt<double>(1), call.ArgAt<double>(2))));
            database.SortedSetRangeByScoreAsync(Arg.Any<RedisKey>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<Exclude>(), Arg.Any<Order>(),
                    Arg.Any<long>(), Arg.Any<long>(), Arg.Any<CommandFlags>())
                .Returns(async call =>
                {
                    var result = Range(call.ArgAt<RedisKey>(0).ToString(), call.ArgAt<double>(1), call.ArgAt<double>(2));
                    var hold = Interlocked.Exchange(ref _hold, null);
                    if (hold is null) return result;
                    hold.Entered.TrySetResult();
                    await hold.Release.Task;
                    return result;
                });
            Multiplexer = Substitute.For<IConnectionMultiplexer>();
            Multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(database);
        }

        public IConnectionMultiplexer Multiplexer { get; }

        public IndexRead HoldNextIndexRead() => _hold = new IndexRead();

        public void Seed(string key, string member, double score) => Store(key, member, score);

        private bool Store(string key, string member, double score)
        {
            lock (_gate)
            {
                if (!_sets.TryGetValue(key, out var set)) _sets[key] = set = new();
                var added = !set.ContainsKey(member);
                set[member] = score;
                return added;
            }
        }

        public double Score(string key, string member)
        {
            lock (_gate) return _sets[key][member];
        }

        public string[] Members(string key)
        {
            lock (_gate) return _sets.TryGetValue(key, out var set) ? set.Keys.ToArray() : [];
        }

        private bool Remove(string key, string member)
        {
            lock (_gate) return _sets.TryGetValue(key, out var set) && set.Remove(member);
        }

        private long RemoveRange(string key, double start, double stop)
        {
            lock (_gate)
            {
                if (!_sets.TryGetValue(key, out var set)) return 0;
                var expired = set.Where(item => item.Value >= start && item.Value <= stop).Select(item => item.Key).ToArray();
                foreach (var member in expired) set.Remove(member);
                return expired.Length;
            }
        }

        private RedisValue[] Range(string key, double start, double stop)
        {
            lock (_gate)
                return _sets.TryGetValue(key, out var set)
                    ? set.Where(item => item.Value >= start && item.Value <= stop).Select(item => (RedisValue)item.Key).ToArray()
                    : [];
        }
    }

    private sealed class TimerSignalTimeProvider : TimeProvider
    {
        public TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimerCreated.TrySetResult();
            return new IdleTimer();
        }

        private sealed class IdleTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
