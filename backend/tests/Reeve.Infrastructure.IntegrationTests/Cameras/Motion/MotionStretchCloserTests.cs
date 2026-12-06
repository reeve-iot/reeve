using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Plugins;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Cameras.Motion;

[Collection("RedisIntegration")]
public sealed class MotionStretchCloserTests(RedisContainerFixture redisFixture) : IAsyncLifetime
{
    private const int Database = 13;

    private static readonly DateTimeOffset Start = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly Guid camera = Guid.NewGuid();
    private readonly List<IConnectionMultiplexer> connections = [];
    private readonly List<Replica> replicas = [];

    private IDatabase Db => connections[0].GetDatabase();

    public async ValueTask InitializeAsync()
    {
        connections.Add(await redisFixture.ConnectAsync(Database));
        await Db.KeyDeleteAsync(MotionKeys.Due);
    }

    public async ValueTask DisposeAsync()
    {
        await Db.KeyDeleteAsync(MotionKeys.Due);
        foreach (var replica in replicas)
        {
            replica.Dispose();
        }

        foreach (var connection in connections)
        {
            connection.Dispose();
        }
    }

    private sealed record Edge(string Type, Guid Camera, Guid Stretch, DateTimeOffset Observed);

    private sealed class RecordingEdges : IMotionEdgePublisher
    {
        private readonly List<Edge> edges = [];
        private readonly MotionEdgePublisher inner;

        public RecordingEdges()
        {
            var services = new ServiceCollection();
            services.AddSingleton(Substitute.For<IDeviceRealtimeNotifier>());
            var feed = new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance);
            feed.Subscribe((snapshot, _) =>
            {
                Add(new Edge(snapshot.EventType, snapshot.LogicalDeviceId, Guid.ParseExact(snapshot.EventId!, "N"), snapshot.ObservedAtUtc!.Value));
                return Task.CompletedTask;
            });
            inner = new MotionEdgePublisher(
                new DeviceEventEdgePublisher(feed, services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, "test"));
        }

        public IReadOnlyList<Edge> All
        {
            get
            {
                lock (edges)
                {
                    return edges.ToArray();
                }
            }
        }

        public IEnumerable<Edge> Of(string type) => All.Where(edge => edge.Type == type);

        public Task PublishStartedAsync(Guid cameraId, Guid stretchId, DateTimeOffset onset, CancellationToken cancellationToken) =>
            inner.PublishStartedAsync(cameraId, stretchId, onset, cancellationToken);

        public Task PublishStoppedAsync(Guid cameraId, Guid stretchId, DateTimeOffset lastHeartbeat, CancellationToken cancellationToken) =>
            inner.PublishStoppedAsync(cameraId, stretchId, lastHeartbeat, cancellationToken);

        private void Add(Edge edge)
        {
            lock (edges)
            {
                edges.Add(edge);
            }
        }
    }

    private sealed class CameraDouble : IMotionCameraCheck
    {
        public HashSet<Guid> Deleted { get; } = [];

        public Task<bool> ExistsAsync(Guid cameraId, CancellationToken cancellationToken) => Task.FromResult(!Deleted.Contains(cameraId));
    }

    private sealed class ChaosLedger(IMotionStretchLedger inner) : IMotionStretchLedger
    {
        private readonly List<string> calls = [];

        public Func<string, int, bool>? FailWhen { get; set; }

        public Action<string>? OnCall { get; set; }

        public TimeSpan? ReportedRunLifetime { get; set; }

        public int Calls(string operation)
        {
            lock (calls)
            {
                return calls.Count(call => call == operation);
            }
        }

        private void Enter(string operation)
        {
            int nth;
            lock (calls)
            {
                calls.Add(operation);
                nth = calls.Count(call => call == operation);
            }

            OnCall?.Invoke(operation);
            if (FailWhen?.Invoke(operation, nth) == true)
            {
                throw new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, $"injected failure of {operation}", null, CommandStatus.Unknown);
            }
        }

        public Task<Guid?> GetOpenStretchAsync(Guid cameraId, CancellationToken cancellationToken)
        {
            Enter(nameof(GetOpenStretchAsync));
            return inner.GetOpenStretchAsync(cameraId, cancellationToken);
        }

        public Task WriteOpeningAsync(Guid cameraId, Guid stretchId, DateTimeOffset onset, DateTimeOffset expectedEnd, CancellationToken cancellationToken)
        {
            Enter(nameof(WriteOpeningAsync));
            return inner.WriteOpeningAsync(cameraId, stretchId, onset, expectedEnd, cancellationToken);
        }

        public Task ExtendExpectedEndAsync(Guid cameraId, Guid stretchId, DateTimeOffset expectedEnd, CancellationToken cancellationToken)
        {
            Enter(nameof(ExtendExpectedEndAsync));
            return inner.ExtendExpectedEndAsync(cameraId, stretchId, expectedEnd, cancellationToken);
        }

        public Task MarkAnnouncedAsync(Guid stretchId, CancellationToken cancellationToken)
        {
            Enter(nameof(MarkAnnouncedAsync));
            return inner.MarkAnnouncedAsync(stretchId, cancellationToken);
        }

        public Task<DateTimeOffset?> GetExpectedEndAsync(Guid cameraId, Guid stretchId, CancellationToken cancellationToken)
        {
            Enter(nameof(GetExpectedEndAsync));
            return inner.GetExpectedEndAsync(cameraId, stretchId, cancellationToken);
        }

        public Task<MotionStretchEntry?> GetEntryAsync(Guid stretchId, CancellationToken cancellationToken)
        {
            Enter(nameof(GetEntryAsync));
            return inner.GetEntryAsync(stretchId, cancellationToken);
        }

        public async Task<MotionRunState> GetRunStateAsync(Guid cameraId, CancellationToken cancellationToken)
        {
            Enter(nameof(GetRunStateAsync));
            var state = await inner.GetRunStateAsync(cameraId, cancellationToken);
            return ReportedRunLifetime is { } lifetime ? state with { Lifetime = lifetime } : state;
        }

        public Task<bool> TryClaimAsync(Guid stretchId, CancellationToken cancellationToken)
        {
            Enter(nameof(TryClaimAsync));
            return inner.TryClaimAsync(stretchId, cancellationToken);
        }

        public Task CompleteAsync(Guid cameraId, Guid stretchId, CancellationToken cancellationToken)
        {
            Enter(nameof(CompleteAsync));
            return inner.CompleteAsync(cameraId, stretchId, cancellationToken);
        }

        public Task<IReadOnlyList<string>> GetOverdueAsync(DateTimeOffset cutoff, int limit, CancellationToken cancellationToken)
        {
            Enter(nameof(GetOverdueAsync));
            return inner.GetOverdueAsync(cutoff, limit, cancellationToken);
        }
    }

    private sealed class Replica : IDisposable
    {
        public required IConnectionMultiplexer Connection { get; init; }

        public required SignalingTime Time { get; init; }

        public required ChaosLedger Ledger { get; init; }

        public required RecordingEdges Edges { get; init; }

        public required CameraDouble Cameras { get; init; }

        public required MotionStretchCloser Closer { get; init; }

        public required MotionStretchOpener Opener { get; init; }

        public void Dispose() => Closer.Dispose();
    }

    private async Task<Replica> NewReplica()
    {
        var connection = await redisFixture.ConnectAsync(Database);
        connections.Add(connection);
        var time = new SignalingTime(Start);
        var ledger = new ChaosLedger(new RedisMotionStretchLedger(connection));
        var edges = new RecordingEdges();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        var cameras = new CameraDouble();
        var closer = new MotionStretchCloser(ledger, cameras, edges, time, lifetime, NullLogger<MotionStretchCloser>.Instance);
        var replica = new Replica
        {
            Connection = connection,
            Time = time,
            Ledger = ledger,
            Edges = edges,
            Cameras = cameras,
            Closer = closer,
            Opener = new MotionStretchOpener(ledger, closer, edges, time, NullLogger<MotionStretchOpener>.Instance),
        };
        replicas.Add(replica);
        return replica;
    }

    private static string IdOf(Guid stretch) => stretch.ToString("N");

    private string Member(Guid stretch) => MotionKeys.DueMember(camera, stretch);

    private Task HoldGateKey(Guid stretch, int milliseconds = 30_000) =>
        Db.StringSetAsync(
            MotionKeys.Run(camera),
            new MotionStretchRecord(stretch, Start, MotionStretchMode.Counted).Encode(),
            TimeSpan.FromMilliseconds(milliseconds));

    private Task LetGateKeyLapse() => Db.KeyDeleteAsync(MotionKeys.Run(camera));

    private async Task<bool> NothingLeftOf(Guid stretch) =>
        !await IsOpen(stretch)
        && !await Db.KeyExistsAsync(MotionKeys.Stretch(stretch))
        && (await Db.StringGetAsync(MotionKeys.Open(camera))).ToString() != IdOf(stretch);

    private async Task<bool> IsOpen(Guid stretch) => await Db.SortedSetScoreAsync(MotionKeys.Due, Member(stretch)) is not null;

    private async Task ExpectNothingLeftOf(Guid stretch)
    {
        for (var attempt = 0; attempt < 1000 && !await NothingLeftOf(stretch); attempt++)
        {
            await Task.Delay(10);
        }

        (await IsOpen(stretch)).Should().BeFalse("the stretch is out of the index");
        (await Db.KeyExistsAsync(MotionKeys.Stretch(stretch))).Should().BeFalse("its record is deleted");
        (await Db.StringGetAsync(MotionKeys.Open(camera))).ToString().Should().NotBe(IdOf(stretch), "the camera no longer points at it");
    }

    private async Task RecordOpening(Replica replica, Guid stretch, DateTimeOffset onset, DateTimeOffset arrival, bool announced)
    {
        await replica.Ledger.WriteOpeningAsync(camera, stretch, onset, arrival + CameraMotionReporting.Hold, default);
        if (announced)
        {
            await replica.Ledger.MarkAnnouncedAsync(stretch, default);
        }
    }

    private static async Task<MotionStretchProbe> StartProbeAsync(Replica replica)
    {
        var timersBefore = replica.Time.TimersCreated;
        var probe = new MotionStretchProbe(replica.Closer, replica.Time, NullLogger<MotionStretchProbe>.Instance);
        await probe.StartAsync(default);
        await Eventually(() => replica.Time.TimersCreated > timersBefore, "the probe's timer exists");
        return probe;
    }

    private static async Task Eventually(Func<bool> condition, string because)
    {
        for (var attempt = 0; attempt < 1000 && !condition(); attempt++)
        {
            await Task.Delay(10);
        }

        condition().Should().BeTrue(because);
    }

    private static async Task AdvanceAndAwaitArm(Replica replica, TimeSpan delta, string because)
    {
        var timersBefore = replica.Time.TimersCreated;
        replica.Time.Advance(delta);
        await Eventually(() => replica.Time.TimersCreated > timersBefore, because);
    }

    private static Task Settle() => Task.Delay(150);

    private static async Task StepUntilDone(Replica replica, Task task, TimeSpan step)
    {
        while (!task.IsCompleted)
        {
            replica.Time.Advance(step);
            await Task.Delay(10);
        }

        await task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task A_stretch_publishes_one_started_when_it_opens_and_one_stopped_when_its_hold_lapses()
    {
        var replica = await NewReplica();
        var stretch = Guid.NewGuid();
        await HoldGateKey(stretch);

        await replica.Opener.OpenAsync(camera, stretch, Start, Start, default);

        replica.Edges.All.Should().ContainSingle().Which.Should().Be(new Edge(DeviceEventTypeTokens.CameraMotionStarted, camera, stretch, Start));
        (await Db.HashGetAsync(MotionKeys.Stretch(stretch), "announced")).ToString().Should().Be("1");
        (await Db.StringGetAsync(MotionKeys.Open(camera))).ToString().Should().Be(IdOf(stretch));
        (await Db.SortedSetScoreAsync(MotionKeys.Due, Member(stretch))).Should().Be(Start.AddSeconds(6).ToUnixTimeMilliseconds());

        await LetGateKeyLapse();
        replica.Time.Advance(TimeSpan.FromSeconds(5.9));
        await Settle();
        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Should().BeEmpty("the hold has not lapsed yet");

        replica.Time.Advance(TimeSpan.FromSeconds(0.1));
        await Eventually(() => replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Any(), "the owner's timer closes the stretch");

        replica.Edges.All.Select(edge => edge.Type).Should().Equal(DeviceEventTypeTokens.CameraMotionStarted, DeviceEventTypeTokens.CameraMotionStopped);
        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Single().Should()
            .Be(new Edge(DeviceEventTypeTokens.CameraMotionStopped, camera, stretch, Start), "the stop reports the last heartbeat's arrival");
        await ExpectNothingLeftOf(stretch);

        replica.Time.Advance(TimeSpan.FromMinutes(2));
        await Settle();
        replica.Edges.All.Should().HaveCount(2, "a closed stretch is never published again");
    }

    [Fact]
    public async Task A_stretch_kept_alive_past_its_first_due_is_looked_at_again_and_not_stopped()
    {
        var replica = await NewReplica();
        var stretch = Guid.NewGuid();
        await HoldGateKey(stretch, milliseconds: 120_000);
        await replica.Opener.OpenAsync(camera, stretch, Start, Start, default);

        await AdvanceAndAwaitArm(replica, TimeSpan.FromSeconds(6), "the owner's timer looks at the live stretch and re-arms");
        replica.Ledger.Calls(nameof(IMotionStretchLedger.GetRunStateAsync)).Should().Be(2);
        await Settle();
        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Should().BeEmpty();
        (await IsOpen(stretch)).Should().BeTrue();

        replica.Time.Advance(TimeSpan.FromSeconds(100));
        await Settle();
        replica.Ledger.Calls(nameof(IMotionStretchLedger.GetRunStateAsync)).Should().Be(2);

        await LetGateKeyLapse();
        replica.Time.Advance(TimeSpan.FromSeconds(30));
        await Eventually(() => replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Any(), "once the gate key is gone the stretch closes");
        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStarted).Should().ContainSingle();
        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Should().ContainSingle();
        await ExpectNothingLeftOf(stretch);
    }

    [Fact]
    public async Task A_masked_stretch_publishes_nothing_at_either_end()
    {
        var replica = await NewReplica();
        var gate = NewGate(replica);
        var store = new RedisMotionStretchStore(replica.Connection);
        await store.RecordPtzSignalAsync(camera, Start, Start.AddSeconds(10), Start, default);

        await gate.OnHeartbeatAsync(camera, DeviceTypes.Camera, null, default);
        replica.Time.Advance(TimeSpan.FromSeconds(2));
        await gate.OnHeartbeatAsync(camera, DeviceTypes.Camera, null, default);
        await LetGateKeyLapse();
        replica.Time.Advance(TimeSpan.FromMinutes(2));
        await replica.Closer.ProbeAsync(default);
        await Settle();

        replica.Edges.All.Should().BeEmpty();
        (await Db.SortedSetLengthAsync(MotionKeys.Due)).Should().Be(0, "a masked stretch is never indexed");
        (await Db.KeyExistsAsync(MotionKeys.Open(camera))).Should().BeFalse();
    }

    [Fact]
    public async Task Heartbeats_through_the_gate_give_one_started_and_one_stopped_at_the_last_heartbeat()
    {
        var replica = await NewReplica();
        var gate = NewGate(replica);

        await gate.OnHeartbeatAsync(camera, DeviceTypes.Camera, null, default);
        for (var i = 0; i < 2; i++)
        {
            replica.Time.Advance(TimeSpan.FromSeconds(2));
            await gate.OnHeartbeatAsync(camera, DeviceTypes.Camera, null, default);
        }

        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStarted).Should().ContainSingle();
        await AdvanceAndAwaitArm(replica, TimeSpan.FromSeconds(2), "the first due looks at the live stretch and re-arms");
        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Should().BeEmpty("the stretch is alive");

        await LetGateKeyLapse();
        replica.Time.Advance(TimeSpan.FromSeconds(7));
        await Eventually(() => replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Any(), "the stretch closes once the gate key is gone");

        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Should().ContainSingle()
            .Which.Observed.Should().Be(Start.AddSeconds(4), "the last heartbeat arrived at 4 s");
        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStarted).Should().ContainSingle();
    }

    private static CameraMotionGate NewGate(Replica replica)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        return new CameraMotionGate(
            new RedisMotionStretchStore(replica.Connection), replica.Opener, replica.Time, lifetime, NullLogger<CameraMotionGate>.Instance);
    }

    [Fact]
    public async Task A_starter_killed_after_recording_the_stretch_is_closed_by_the_probe_with_both_edges()
    {
        var starter = await NewReplica();
        var survivor = await NewReplica();
        var stretch = Guid.NewGuid();
        var onset = Start.AddSeconds(-1);
        await RecordOpening(starter, stretch, onset, Start, announced: false);

        survivor.Time.Advance(TimeSpan.FromSeconds(15));
        (await survivor.Closer.ProbeAsync(default)).Should().Be(0, "the stretch ended 9 s ago, inside the grace");
        survivor.Time.Advance(TimeSpan.FromSeconds(1));
        (await survivor.Closer.ProbeAsync(default)).Should().Be(1, "10 s past its end the probe takes it");

        survivor.Edges.All.Should().Equal(
            new Edge(DeviceEventTypeTokens.CameraMotionStarted, camera, stretch, onset),
            new Edge(DeviceEventTypeTokens.CameraMotionStopped, camera, stretch, Start));
        await ExpectNothingLeftOf(stretch);
    }

    [Fact]
    public async Task A_starter_killed_after_announcing_leaves_one_stopped_to_the_probe()
    {
        var starter = await NewReplica();
        var survivor = await NewReplica();
        var stretch = Guid.NewGuid();
        await starter.Opener.OpenAsync(camera, stretch, Start, Start, default);

        survivor.Time.Advance(TimeSpan.FromSeconds(16));
        await survivor.Closer.ProbeAsync(default);

        starter.Edges.Of(DeviceEventTypeTokens.CameraMotionStarted).Should().ContainSingle();
        survivor.Edges.Of(DeviceEventTypeTokens.CameraMotionStarted).Should().BeEmpty("it was announced");
        survivor.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Should().ContainSingle();
        await ExpectNothingLeftOf(stretch);
    }

    [Fact]
    public async Task On_a_single_node_a_restart_within_the_hold_is_closed_by_the_probe_within_forty_seconds_of_the_end()
    {
        var before = await NewReplica();
        var stretch = Guid.NewGuid();
        await HoldGateKey(stretch);
        await before.Opener.OpenAsync(camera, stretch, Start, Start, default);
        before.Closer.Dispose();

        var after = await NewReplica();
        after.Time.Advance(TimeSpan.FromSeconds(1));
        using var probe = await StartProbeAsync(after);
        await LetGateKeyLapse();

        after.Time.Advance(MotionStretchTiming.ProbeEvery);
        await Eventually(() => after.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Any(), "the first tick closes the stretch");
        await probe.StopAsync(default);

        after.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Should().ContainSingle();
        var end = Start.AddSeconds(6);
        after.Time.GetUtcNow().Should().BeOnOrBefore(end.AddSeconds(40), "the stop came with the first tick");
        await ExpectNothingLeftOf(stretch);
    }

    [Fact]
    public async Task Closers_racing_for_one_stretch_publish_one_stopped()
    {
        var stretch = Guid.NewGuid();
        var racers = new List<Replica>();
        for (var i = 0; i < 6; i++)
        {
            var racer = await NewReplica();
            racer.Time.Advance(TimeSpan.FromSeconds(20));
            racers.Add(racer);
        }

        await RecordOpening(racers[0], stretch, Start, Start, announced: true);
        var outcomes = await Task.WhenAll(racers.Select(racer => Task.Run(() => racer.Closer.CloseAsync(camera, stretch, default))));

        racers.Sum(racer => racer.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Count()).Should().Be(1);
        outcomes.Count(outcome => outcome == MotionCloseOutcome.Closed).Should().Be(1);
        outcomes.Should().NotBeEmpty().And.OnlyContain(outcome => outcome != MotionCloseOutcome.Failed);
        await ExpectNothingLeftOf(stretch);
    }

    [Fact]
    public async Task A_closer_killed_after_publishing_and_before_the_final_transaction_repeats_the_same_edges_later()
    {
        var dying = await NewReplica();
        var survivor = await NewReplica();
        var stretch = Guid.NewGuid();
        var onset = Start.AddSeconds(-2);
        await RecordOpening(dying, stretch, onset, Start, announced: false);
        dying.Time.Advance(TimeSpan.FromSeconds(20));
        survivor.Time.Advance(TimeSpan.FromSeconds(20));
        dying.Ledger.FailWhen = (operation, _) => operation == nameof(IMotionStretchLedger.CompleteAsync);

        (await dying.Closer.CloseAsync(camera, stretch, default)).Should().Be(MotionCloseOutcome.Failed);

        dying.Edges.All.Select(edge => edge.Type).Should().Equal(DeviceEventTypeTokens.CameraMotionStarted, DeviceEventTypeTokens.CameraMotionStopped);
        (await IsOpen(stretch)).Should().BeTrue("the final transaction never ran");
        (await survivor.Closer.CloseAsync(camera, stretch, default)).Should().Be(MotionCloseOutcome.HeldElsewhere, "the dead closer's claim holds for a minute");
        survivor.Edges.All.Should().BeEmpty();

        await Db.KeyDeleteAsync(MotionKeys.Closing(stretch));
        (await survivor.Closer.CloseAsync(camera, stretch, default)).Should().Be(MotionCloseOutcome.Closed);

        survivor.Edges.All.Should().Equal(dying.Edges.All, "the repeat carries the same camera, stretch and observed instant");
        await ExpectNothingLeftOf(stretch);
        (await survivor.Closer.CloseAsync(camera, stretch, default)).Should().Be(MotionCloseOutcome.AlreadyClosed);
    }

    [Fact]
    public async Task A_claim_lasts_a_minute_and_then_lapses_by_itself()
    {
        var replica = await NewReplica();
        var stretch = Guid.NewGuid();
        await RecordOpening(replica, stretch, Start, Start, announced: true);
        replica.Time.Advance(TimeSpan.FromSeconds(20));

        (await replica.Ledger.TryClaimAsync(stretch, default)).Should().BeTrue();
        (await replica.Ledger.TryClaimAsync(stretch, default)).Should().BeFalse();
        var left = await Db.KeyTimeToLiveAsync(MotionKeys.Closing(stretch));
        left.Should().BeGreaterThan(TimeSpan.FromSeconds(55)).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(60));

        await Db.KeyExpireAsync(MotionKeys.Closing(stretch), TimeSpan.FromMilliseconds(100));
        await Task.Delay(300);
        (await replica.Closer.CloseAsync(camera, stretch, default)).Should().Be(MotionCloseOutcome.Closed);
    }

    [Fact]
    public async Task A_new_stretch_closes_the_cameras_unclosed_one_before_it_is_announced()
    {
        var replica = await NewReplica();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await replica.Opener.OpenAsync(camera, first, Start, Start, default);
        var later = Start.AddSeconds(9);
        await HoldGateKey(second);

        await replica.Opener.OpenAsync(camera, second, later, later, default);

        replica.Edges.All.Should().Equal(
            new Edge(DeviceEventTypeTokens.CameraMotionStarted, camera, first, Start),
            new Edge(DeviceEventTypeTokens.CameraMotionStopped, camera, first, Start),
            new Edge(DeviceEventTypeTokens.CameraMotionStarted, camera, second, later));
        await ExpectNothingLeftOf(first);
        (await Db.StringGetAsync(MotionKeys.Open(camera))).ToString().Should().Be(IdOf(second));
        (await IsOpen(second)).Should().BeTrue();
    }

    [Fact]
    public async Task An_opening_waits_for_a_closer_holding_the_previous_stretch_and_then_announces()
    {
        var replica = await NewReplica();
        var other = await NewReplica();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await RecordOpening(other, first, Start, Start, announced: true);
        await HoldGateKey(second);
        replica.Time.Advance(TimeSpan.FromSeconds(8));
        await Db.StringSetAsync(MotionKeys.Closing(first), "1", TimeSpan.FromSeconds(60));

        var opening = replica.Opener.OpenAsync(camera, second, replica.Time.GetUtcNow(), replica.Time.GetUtcNow(), default);
        await Eventually(() => replica.Ledger.Calls(nameof(IMotionStretchLedger.GetExpectedEndAsync)) >= 2, "the opening is waiting for the other closer");
        replica.Time.Advance(TimeSpan.FromMilliseconds(300));
        await Settle();
        opening.IsCompleted.Should().BeFalse("the other closer still holds the claim");
        replica.Edges.All.Should().BeEmpty("nothing is announced while the opening waits");

        await other.Ledger.CompleteAsync(camera, first, default);
        await StepUntilDone(replica, opening, TimeSpan.FromMilliseconds(100));

        replica.Edges.All.Should().ContainSingle().Which.Type.Should().Be(DeviceEventTypeTokens.CameraMotionStarted);
        (await IsOpen(second)).Should().BeTrue();
    }

    [Fact]
    public async Task An_opening_announces_after_a_second_even_if_the_previous_closer_never_finishes()
    {
        var replica = await NewReplica();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await RecordOpening(replica, first, Start, Start, announced: true);
        await HoldGateKey(second);
        replica.Time.Advance(TimeSpan.FromSeconds(8));
        await Db.StringSetAsync(MotionKeys.Closing(first), "1", TimeSpan.FromSeconds(60));

        var opening = replica.Opener.OpenAsync(camera, second, replica.Time.GetUtcNow(), replica.Time.GetUtcNow(), default);
        await Eventually(() => replica.Ledger.Calls(nameof(IMotionStretchLedger.GetExpectedEndAsync)) >= 2, "the opening is waiting");
        replica.Time.Advance(TimeSpan.FromMilliseconds(900));
        await Settle();
        opening.IsCompleted.Should().BeFalse("a second has not passed");

        await StepUntilDone(replica, opening, TimeSpan.FromMilliseconds(100));

        replica.Edges.All.Should().ContainSingle().Which.Should().Match<Edge>(edge => edge.Type == DeviceEventTypeTokens.CameraMotionStarted && edge.Stretch == second);
        (await IsOpen(first)).Should().BeTrue("the other closer still has it");
        (await IsOpen(second)).Should().BeTrue();
    }

    [Fact]
    public async Task A_close_failing_on_a_redis_error_is_retried_with_growing_waits_and_closes_once_redis_answers()
    {
        var replica = await NewReplica();
        var stretch = Guid.NewGuid();
        await replica.Opener.OpenAsync(camera, stretch, Start, Start, default);
        replica.Ledger.FailWhen = (operation, nth) => operation == nameof(IMotionStretchLedger.GetExpectedEndAsync) && nth <= 2;
        var looks = () => replica.Ledger.Calls(nameof(IMotionStretchLedger.GetExpectedEndAsync));

        await AdvanceAndAwaitArm(replica, TimeSpan.FromSeconds(6), "the owner's timer fires, fails and backs off");
        looks().Should().Be(1);
        replica.Time.Advance(TimeSpan.FromMilliseconds(999));
        await Settle();
        looks().Should().Be(1, "the first retry waits a second");

        await AdvanceAndAwaitArm(replica, TimeSpan.FromMilliseconds(1), "the first retry fires, fails and backs off");
        looks().Should().Be(2);
        replica.Time.Advance(TimeSpan.FromMilliseconds(1999));
        await Settle();
        looks().Should().Be(2, "the second retry waits two seconds");
        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Should().BeEmpty();

        replica.Time.Advance(TimeSpan.FromMilliseconds(1));
        await Eventually(() => replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Any(), "Redis answers and the stretch closes");

        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Should().ContainSingle();
        await ExpectNothingLeftOf(stretch);
    }

    [Fact]
    public async Task A_close_failing_after_it_took_the_claim_is_finished_by_the_probe_once_the_claim_lapses()
    {
        var replica = await NewReplica();
        var stretch = Guid.NewGuid();
        await replica.Opener.OpenAsync(camera, stretch, Start, Start, default);
        replica.Ledger.FailWhen = (operation, nth) => operation == nameof(IMotionStretchLedger.GetEntryAsync) && nth == 1;

        await AdvanceAndAwaitArm(replica, TimeSpan.FromSeconds(6), "the close fails after claiming and backs off");
        replica.Ledger.Calls(nameof(IMotionStretchLedger.GetEntryAsync)).Should().Be(1);
        replica.Time.Advance(TimeSpan.FromSeconds(1));
        await Eventually(() => replica.Ledger.Calls(nameof(IMotionStretchLedger.TryClaimAsync)) == 2, "the retry meets its own claim");
        await Settle();
        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Should().BeEmpty("the claim is still held");

        await Db.KeyExpireAsync(MotionKeys.Closing(stretch), TimeSpan.FromMilliseconds(100));
        await Task.Delay(300);
        replica.Time.Advance(TimeSpan.FromSeconds(30));
        await replica.Closer.ProbeAsync(default);

        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Should().ContainSingle();
        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStarted).Should().ContainSingle();
        await ExpectNothingLeftOf(stretch);
    }

    [Fact]
    public async Task During_an_outage_nothing_opens_and_an_open_stretch_closes_once_redis_answers()
    {
        var replica = await NewReplica();
        var stretch = Guid.NewGuid();
        await RecordOpening(replica, stretch, Start, Start, announced: true);
        var outage = true;
        replica.Ledger.FailWhen = (_, _) => outage;
        using var probe = await StartProbeAsync(replica);

        replica.Time.Advance(TimeSpan.FromSeconds(30));
        await Eventually(() => replica.Ledger.Calls(nameof(IMotionStretchLedger.GetOverdueAsync)) == 1, "the first tick fails");
        replica.Time.Advance(TimeSpan.FromSeconds(30));
        await Eventually(() => replica.Ledger.Calls(nameof(IMotionStretchLedger.GetOverdueAsync)) == 2, "the loop survives the error");
        replica.Edges.All.Should().BeEmpty();
        (await IsOpen(stretch)).Should().BeTrue();

        outage = false;
        replica.Time.Advance(TimeSpan.FromSeconds(30));
        await Eventually(() => replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Any(), "the next tick closes it");
        await probe.StopAsync(default);

        replica.Edges.All.Should().ContainSingle().Which.Type.Should().Be(DeviceEventTypeTokens.CameraMotionStopped);
        await ExpectNothingLeftOf(stretch);
    }

    [Fact]
    public async Task A_heartbeat_during_an_outage_opens_nothing()
    {
        var replica = await NewReplica();
        var down = Substitute.For<IMotionStretchStore>();
        down.GetPtzWindowAsync(default, default).ThrowsAsyncForAnyArgs(new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, "down", null, CommandStatus.Unknown));
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        var gate = new CameraMotionGate(down, replica.Opener, replica.Time, lifetime, NullLogger<CameraMotionGate>.Instance);

        await gate.OnHeartbeatAsync(camera, DeviceTypes.Camera, null, default);

        replica.Edges.All.Should().BeEmpty();
        replica.Ledger.Calls(nameof(IMotionStretchLedger.WriteOpeningAsync)).Should().Be(0);
        (await Db.KeyExistsAsync(MotionKeys.Open(camera))).Should().BeFalse();
    }

    [Fact]
    public async Task A_stale_due_score_re_arms_no_sooner_than_a_second_and_not_in_the_past()
    {
        var replica = await NewReplica();
        var stretch = Guid.NewGuid();
        await RecordOpening(replica, stretch, Start.AddHours(-1), Start.AddHours(-1), announced: true);
        await HoldGateKey(stretch);
        replica.Ledger.ReportedRunLifetime = TimeSpan.FromMilliseconds(300);

        (await replica.Closer.CloseAsync(camera, stretch, default)).Should().Be(MotionCloseOutcome.Rearmed);
        var looks = () => replica.Ledger.Calls(nameof(IMotionStretchLedger.GetExpectedEndAsync));
        looks().Should().Be(1);

        replica.Time.Advance(TimeSpan.FromMilliseconds(999));
        await Settle();
        looks().Should().Be(1, "the score says an hour ago, the floor says a second from now");
        replica.Time.Advance(TimeSpan.FromMilliseconds(1));
        await Eventually(() => looks() == 2, "the re-armed timer fires at the floor");
    }

    [Fact]
    public async Task A_member_of_a_deleted_camera_is_dropped_without_publishing()
    {
        var replica = await NewReplica();
        var stretch = Guid.NewGuid();
        await RecordOpening(replica, stretch, Start, Start, announced: false);
        replica.Time.Advance(TimeSpan.FromSeconds(20));
        replica.Cameras.Deleted.Add(camera);

        (await replica.Closer.CloseAsync(camera, stretch, default)).Should().Be(MotionCloseOutcome.Dropped);

        replica.Edges.All.Should().BeEmpty();
        await ExpectNothingLeftOf(stretch);
        (await Db.KeyExistsAsync(MotionKeys.Closing(stretch))).Should().BeFalse("a dropped stretch is not even claimed");
    }

    private static bool InWholeMilliseconds(DateTimeOffset instant) => instant.Ticks % TimeSpan.TicksPerMillisecond == 0;

    [Fact]
    public async Task A_started_edge_published_again_by_a_recovery_close_is_the_same_event_at_sub_millisecond_precision()
    {
        var starter = await NewReplica();
        var survivor = await NewReplica();
        var stretch = Guid.NewGuid();
        var arrival = Start.AddTicks(1_234_567);
        starter.Ledger.FailWhen = (operation, _) => operation == nameof(IMotionStretchLedger.MarkAnnouncedAsync);

        var opening = () => starter.Opener.OpenAsync(camera, stretch, arrival, arrival, default);
        (await opening.Should().ThrowAsync<MotionStartAnnouncedException>("the starter lost Redis after publishing"))
            .WithInnerException<RedisConnectionException>();
        survivor.Time.Advance(TimeSpan.FromSeconds(20));
        (await survivor.Closer.CloseAsync(camera, stretch, default)).Should().Be(MotionCloseOutcome.Closed);

        var first = starter.Edges.Of(DeviceEventTypeTokens.CameraMotionStarted).Should().ContainSingle().Subject;
        var repeat = survivor.Edges.Of(DeviceEventTypeTokens.CameraMotionStarted).Should().ContainSingle().Subject;
        repeat.Should().Be(first, "a repeat carries the stretch id and the observed instant of the first publication");
        InWholeMilliseconds(first.Observed).Should().BeTrue();
    }

    [Fact]
    public async Task A_stopped_edge_published_again_by_a_recovery_close_is_the_same_event_at_sub_millisecond_precision()
    {
        var dying = await NewReplica();
        var survivor = await NewReplica();
        var stretch = Guid.NewGuid();
        var arrival = Start.AddTicks(1_234_567);
        await dying.Opener.OpenAsync(camera, stretch, arrival, arrival, default);
        dying.Closer.Dispose();
        dying.Time.Advance(TimeSpan.FromSeconds(20));
        survivor.Time.Advance(TimeSpan.FromSeconds(20));
        dying.Ledger.FailWhen = (operation, _) => operation == nameof(IMotionStretchLedger.CompleteAsync);
        (await dying.Closer.CloseAsync(camera, stretch, default)).Should().Be(MotionCloseOutcome.Failed);

        await Db.KeyDeleteAsync(MotionKeys.Closing(stretch));
        (await survivor.Closer.CloseAsync(camera, stretch, default)).Should().Be(MotionCloseOutcome.Closed);

        var first = dying.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Should().ContainSingle().Subject;
        var repeat = survivor.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Should().ContainSingle().Subject;
        repeat.Should().Be(first);
        InWholeMilliseconds(first.Observed).Should().BeTrue();
        first.Observed.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(arrival.ToUnixTimeMilliseconds()));
    }

    [Fact]
    public async Task An_opening_ends_the_stretch_a_hold_after_its_arrival_not_after_its_onset()
    {
        var replica = await NewReplica();
        var stretch = Guid.NewGuid();
        var onset = Start.AddSeconds(-3);
        await replica.Opener.OpenAsync(camera, stretch, onset, Start, default);

        replica.Edges.All.Should().ContainSingle().Which.Observed.Should().Be(onset);
        (await replica.Ledger.GetExpectedEndAsync(camera, stretch, default)).Should().Be(Start.AddSeconds(6));
        (await replica.Ledger.GetEntryAsync(stretch, default)).Should().Be(new MotionStretchEntry(onset, true));

        replica.Time.Advance(TimeSpan.FromSeconds(5.9));
        await Settle();
        replica.Ledger.Calls(nameof(IMotionStretchLedger.GetExpectedEndAsync)).Should().Be(1, "only this test's own read so far");
        replica.Time.Advance(TimeSpan.FromSeconds(0.1));
        await Eventually(() => replica.Ledger.Calls(nameof(IMotionStretchLedger.GetExpectedEndAsync)) == 2, "the owner's timer fires a hold after the arrival");
    }

    [Fact]
    public async Task A_heartbeat_that_landed_while_the_opening_waited_still_moves_the_end_of_the_stretch()
    {
        var replica = await NewReplica();
        var stretch = Guid.NewGuid();
        var arrival = Start.AddSeconds(-4);
        await HoldGateKey(stretch);

        await replica.Opener.OpenAsync(camera, stretch, arrival, arrival, default);

        (await replica.Ledger.GetExpectedEndAsync(camera, stretch, default)).Should().Be(Start.AddSeconds(6));
        await LetGateKeyLapse();
        replica.Time.Advance(TimeSpan.FromSeconds(6));
        await Eventually(() => replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Any(), "the owner's timer was armed for the later end");
        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Single().Observed.Should().Be(Start, "the last heartbeat arrived at the start of the clock");
    }

    [Fact]
    public async Task An_opening_whose_gate_key_shows_no_later_heartbeat_keeps_the_first_arrival_as_the_end()
    {
        var replica = await NewReplica();
        var stretch = Guid.NewGuid();
        await HoldGateKey(stretch);
        await replica.Opener.OpenAsync(camera, stretch, Start, Start, default);

        replica.Ledger.Calls(nameof(IMotionStretchLedger.ExtendExpectedEndAsync)).Should().Be(0);
        (await replica.Ledger.GetExpectedEndAsync(camera, stretch, default)).Should().Be(Start.AddSeconds(6));
    }

    [Fact]
    public async Task The_wait_for_a_previous_closer_is_measured_in_time_so_slow_round_trips_do_not_stretch_it()
    {
        var replica = await NewReplica();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await RecordOpening(replica, first, Start, Start, announced: true);
        await HoldGateKey(second);
        replica.Time.Advance(TimeSpan.FromSeconds(8));
        await Db.StringSetAsync(MotionKeys.Closing(first), "1", TimeSpan.FromSeconds(60));
        replica.Ledger.OnCall = operation =>
        {
            if (operation == nameof(IMotionStretchLedger.GetExpectedEndAsync))
            {
                replica.Time.Advance(TimeSpan.FromMilliseconds(400));
            }
        };

        var opening = replica.Opener.OpenAsync(camera, second, replica.Time.GetUtcNow(), replica.Time.GetUtcNow(), default);
        await StepUntilDone(replica, opening, TimeSpan.FromMilliseconds(100));

        replica.Ledger.Calls(nameof(IMotionStretchLedger.GetExpectedEndAsync)).Should().BeLessThanOrEqualTo(5, "ten polls of a hundred milliseconds would be a second only on a fast Redis");
        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStarted).Should().ContainSingle();
    }

    [Fact]
    public async Task Completing_an_old_stretch_leaves_the_pointer_to_a_newer_one_alone()
    {
        var replica = await NewReplica();
        var older = Guid.NewGuid();
        var newer = Guid.NewGuid();
        await RecordOpening(replica, older, Start, Start, announced: true);
        await RecordOpening(replica, newer, Start.AddSeconds(1), Start.AddSeconds(1), announced: true);

        await replica.Ledger.CompleteAsync(camera, older, default);

        (await Db.StringGetAsync(MotionKeys.Open(camera))).ToString().Should().Be(IdOf(newer), "the camera still points at the newer stretch");
        (await IsOpen(older)).Should().BeFalse();
        (await IsOpen(newer)).Should().BeTrue();

        await replica.Ledger.CompleteAsync(camera, newer, default);
        (await Db.KeyExistsAsync(MotionKeys.Open(camera))).Should().BeFalse("the pointer goes with the stretch it names");
    }

    [Fact]
    public async Task Marking_a_closed_stretch_announced_does_not_bring_its_record_back()
    {
        var replica = await NewReplica();
        var stretch = Guid.NewGuid();
        await RecordOpening(replica, stretch, Start, Start, announced: false);
        await replica.Ledger.CompleteAsync(camera, stretch, default);

        await replica.Ledger.MarkAnnouncedAsync(stretch, default);

        (await Db.KeyExistsAsync(MotionKeys.Stretch(stretch))).Should().BeFalse("a late mark must not leave a record nobody deletes");
    }

    [Fact]
    public async Task The_probe_takes_the_oldest_overdue_stretches_first_and_no_more_than_a_batch()
    {
        var replica = await NewReplica();
        var members = new List<(Guid Camera, Guid Stretch)>();
        for (var i = 0; i < MotionStretchTiming.ProbeBatch + 8; i++)
        {
            var cameraId = Guid.NewGuid();
            var stretch = Guid.NewGuid();
            members.Add((cameraId, stretch));
            var arrival = Start.AddSeconds(i);
            await replica.Ledger.WriteOpeningAsync(cameraId, stretch, arrival, arrival + CameraMotionReporting.Hold, default);
            await replica.Ledger.MarkAnnouncedAsync(stretch, default);
        }

        var cutoff = Start.AddSeconds(100);
        var overdue = await replica.Ledger.GetOverdueAsync(cutoff, MotionStretchTiming.ProbeBatch, default);
        overdue.Should().Equal(members.Take(MotionStretchTiming.ProbeBatch).Select(m => MotionKeys.DueMember(m.Camera, m.Stretch)), "oldest first, limited to the batch");

        replica.Time.Advance(TimeSpan.FromSeconds(100) + MotionStretchTiming.ProbeGrace);
        (await replica.Closer.ProbeAsync(default)).Should().Be(MotionStretchTiming.ProbeBatch);

        var stopped = replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Select(edge => edge.Stretch).ToArray();
        stopped.Should().BeEquivalentTo(members.Take(MotionStretchTiming.ProbeBatch).Select(m => m.Stretch));
        (await Db.SortedSetLengthAsync(MotionKeys.Due)).Should().Be(8, "the rest wait for the next tick");

        (await replica.Closer.ProbeAsync(default)).Should().Be(8);
        replica.Edges.Of(DeviceEventTypeTokens.CameraMotionStopped).Should().HaveCount(MotionStretchTiming.ProbeBatch + 8);
    }
}
