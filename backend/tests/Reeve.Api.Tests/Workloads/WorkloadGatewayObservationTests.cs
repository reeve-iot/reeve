using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Api.Workloads;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Api.Tests.Workloads;

public sealed class WorkloadGatewayObservationTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Instance = new("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    private readonly Timeline _timeline = new();

    private static HelloFrame Hello() => new(Instance.ToString(), "1.0.0", "spec-hash", new ProtocolRange("1", "1"));

    private static string StateFrame(string messageId) =>
        SessionProtocol.Serialize(SessionProtocol.CreateData(
            new DeviceStateMessage("dev", new Dictionary<string, object> { ["on"] = true })) with { MessageId = messageId });

    private static string CommandResponseFrame(string messageId) =>
        SessionProtocol.Serialize(SessionProtocol.CreateCommandResponse(new AdapterCommandResponse(Guid.NewGuid(), true)) with
        {
            MessageId = messageId,
        });

    private WorkloadGatewayConnection NewConnection(FakeSocket socket, IObservationSession observation, IWorkloadSessionSink? sink = null) =>
        new(socket, Instance, Guid.NewGuid(), Hello(), Now, null, sink ?? new RecordingSink(_timeline), observation, new FakeConfigActionRunner(), TimeProvider.System, NullLogger.Instance);

    private static Task DrainAsync(WorkloadGatewayConnection connection, Func<DateTimeOffset>? clock = null) =>
        connection.ReceiveLoopAsync(clock ?? (() => Now), _ => Task.CompletedTask, CancellationToken.None);

    [Fact]
    public async Task An_observed_frame_is_assigned_after_its_ack_dispatched_inside_the_gate_and_completed_after_the_sink()
    {
        using var socket = new FakeSocket(_timeline);
        var observation = new RecordingSession(_timeline);
        var connection = NewConnection(socket, observation);
        socket.Enqueue(StateFrame("m1"));
        socket.Complete();

        await DrainAsync(connection);

        _timeline.Events.Should().Equal("ack:m1", "assign:m1", "offer:m1", "enter", "sink:state", "exit", "completed:1", "peer-close");
    }

    [Fact]
    public async Task A_sink_that_throws_still_releases_the_gate_and_completes_the_frame()
    {
        using var socket = new FakeSocket(_timeline);
        var observation = new RecordingSession(_timeline);
        var connection = NewConnection(socket, observation, new RecordingSink(_timeline, throwOnState: true));
        socket.Enqueue(StateFrame("m1"));
        socket.Enqueue(StateFrame("m2"));
        socket.Complete();

        await DrainAsync(connection);

        _timeline.Events.Should().Equal(
            "ack:m1", "assign:m1", "offer:m1", "enter", "sink:state", "exit", "completed:1",
            "ack:m2", "assign:m2", "offer:m2", "enter", "sink:state", "exit", "completed:2", "peer-close");
    }

    [Fact]
    public async Task A_redelivered_message_is_acked_again_but_assigned_once()
    {
        using var socket = new FakeSocket(_timeline);
        var observation = new RecordingSession(_timeline);
        var connection = NewConnection(socket, observation);
        socket.Enqueue(StateFrame("m1"));
        socket.Enqueue(StateFrame("m1"));
        socket.Complete();

        await DrainAsync(connection);

        _timeline.Events.Count(e => e == "ack:m1").Should().Be(2);
        _timeline.Events.Count(e => e == "assign:m1").Should().Be(1);
        _timeline.Events.Count(e => e.StartsWith("completed:", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task Heartbeats_are_never_offered_and_command_responses_do_not_enter_the_gate()
    {
        using var socket = new FakeSocket(_timeline);
        var observation = new RecordingSession(_timeline) { AssignNothing = true };
        var connection = NewConnection(socket, observation);
        socket.Enqueue(SessionProtocol.Serialize(SessionProtocol.CreateHeartbeat()));
        socket.Enqueue(CommandResponseFrame("r1"));
        socket.Complete();

        await DrainAsync(connection);

        _timeline.Events.Should().Equal("ack:r1", "assign:r1", "offer:r1", "sink:command_response", "peer-close");
    }

    [Fact]
    public async Task Assign_receives_the_time_the_frame_arrived()
    {
        using var socket = new FakeSocket(_timeline);
        var observation = new RecordingSession(_timeline);
        var connection = NewConnection(socket, observation);
        var arrivedAt = Now.AddMinutes(3);
        socket.Enqueue(StateFrame("m1"));
        socket.Complete();

        await DrainAsync(connection, () => arrivedAt);

        observation.ReceivedAt.Should().Equal(arrivedAt);
    }

    [Fact]
    public async Task A_frame_waiting_for_the_gate_when_the_session_closes_is_abandoned_not_completed_and_the_loop_unwinds()
    {
        using var socket = new FakeSocket(_timeline);
        var observation = new RecordingSession(_timeline) { GateWaitsForCancellation = true };
        var connection = NewConnection(socket, observation);
        socket.Enqueue(StateFrame("m1"));
        var loop = DrainAsync(connection);
        await observation.Entering.WaitAsync(Deadline);

        await connection.CloseAsync("closing", CancellationToken.None);

        await loop.Invoking(l => l.WaitAsync(Deadline)).Should().ThrowAsync<OperationCanceledException>(
            "cancellation propagates out of dispatch exactly as it did from the sink");
        _timeline.Events.Should().Equal(["ack:m1", "assign:m1", "offer:m1", "abandoned:1"],
            "the sink never ran, so the frame must not count as applied");
    }

    [Fact]
    public async Task A_sink_cancelled_by_the_closing_session_leaves_its_frame_abandoned_not_completed()
    {
        using var socket = new FakeSocket(_timeline);
        var observation = new RecordingSession(_timeline);
        var sink = new RecordingSink(_timeline) { CancelState = true };
        var connection = NewConnection(socket, observation, sink);
        socket.Enqueue(StateFrame("m1"));
        var loop = DrainAsync(connection);
        await sink.Entered.WaitAsync(Deadline);

        await connection.CloseAsync("closing", CancellationToken.None);

        await loop.Invoking(l => l.WaitAsync(Deadline)).Should().ThrowAsync<OperationCanceledException>();
        _timeline.Events.Should().Contain("abandoned:1").And.NotContain("completed:1",
            "a sink the close cancelled may not have applied the frame, and a false hole costs only a checkpoint round");
    }

    [Fact]
    public async Task A_frame_the_handover_holds_back_is_acked_and_assigned_but_reaches_the_sink_only_when_it_is_released()
    {
        using var socket = new FakeSocket(_timeline);
        var observation = new RecordingSession(_timeline) { BufferFrames = 2 };
        var connection = NewConnection(socket, observation);
        socket.Enqueue(StateFrame("m1"));
        socket.Enqueue(StateFrame("m2"));
        socket.Enqueue(StateFrame("m3"));
        socket.Complete();

        await DrainAsync(connection);

        _timeline.Events.Should().Equal(
            "ack:m1", "assign:m1", "offer:m1", "buffered:m1",
            "ack:m2", "assign:m2", "offer:m2", "buffered:m2",
            "ack:m3", "assign:m3", "offer:m3", "enter", "sink:state", "exit", "completed:3", "peer-close");

        observation.Offered.Should().Equal(1, 2, 3);

        foreach (var held in observation.Held) await held();

        _timeline.Events.Should().EndWith(new[]
        {
            "enter", "sink:state", "exit", "completed:1", "enter", "sink:state", "exit", "completed:2",
        });
    }

    [Fact]
    public async Task A_held_frame_released_after_the_session_closed_is_abandoned_not_completed()
    {
        using var socket = new FakeSocket(_timeline);
        var observation = new RecordingSession(_timeline) { BufferFrames = 1, GateWaitsForCancellation = true };
        var connection = NewConnection(socket, observation);
        socket.Enqueue(StateFrame("m1"));
        var loop = DrainAsync(connection);
        await observation.Buffered.WaitAsync(Deadline);

        await connection.CloseAsync("closing", CancellationToken.None);
        try
        {
            await loop.WaitAsync(Deadline);
        }
        catch (OperationCanceledException)
        {
        }

        await observation.Held.Single().Invoking(dispatch => dispatch()).Should().ThrowAsync<OperationCanceledException>(
            "the handover's flush stops at a dispatch the closing session cancelled");

        _timeline.Events.Should().Contain("abandoned:1").And.NotContain("completed:1").And.NotContain("sink:state");
    }

    [Fact]
    public async Task A_held_frame_is_dispatched_once_however_often_its_release_is_asked_for()
    {
        using var socket = new FakeSocket(_timeline);
        var observation = new RecordingSession(_timeline) { BufferFrames = 1 };
        var connection = NewConnection(socket, observation);
        socket.Enqueue(StateFrame("m1"));
        socket.Enqueue(StateFrame("m1"));
        socket.Complete();

        await DrainAsync(connection);

        observation.Held.Should().HaveCount(1);
        _timeline.Events.Count(e => e == "offer:m1").Should().Be(1);
        await observation.Held.Single()();

        _timeline.Events.Count(e => e == "sink:state").Should().Be(1);
        _timeline.Events.Count(e => e == "completed:1").Should().Be(1);
    }

    [Fact]
    public async Task A_session_that_buffers_nothing_dispatches_every_frame_as_it_arrives()
    {
        using var socket = new FakeSocket(_timeline);
        var connection = NewConnection(socket, NoObservationSession.Instance);
        socket.Enqueue(StateFrame("m1"));
        socket.Enqueue(CommandResponseFrame("r1"));
        socket.Complete();

        await DrainAsync(connection);

        _timeline.Events.Should().Equal("ack:m1", "sink:state", "ack:r1", "sink:command_response", "peer-close");
    }

    [Fact]
    public async Task A_deferred_session_does_nothing_until_set_and_forwards_everything_afterwards()
    {
        var deferred = new DeferredObservationSession();
        var frame = SessionProtocol.Parse(StateFrame("m1")).Envelope!;

        deferred.Assign(frame, Now).Should().Be(0);
        (await deferred.TryBufferAsync(frame, 1, () => Task.CompletedTask)).Should().BeFalse();
        (await deferred.EnterDispatchAsync(CancellationToken.None)).Dispose();
        await deferred.RunAsync(CancellationToken.None);
        await deferred.CloseAsync(CancellationToken.None);
        _timeline.Events.Should().BeEmpty();

        var target = new RecordingSession(_timeline) { OnRun = _ => Task.CompletedTask };
        deferred.Set(target);
        deferred.Assign(frame, Now).Should().Be(1);
        (await deferred.TryBufferAsync(frame, 1, () => Task.CompletedTask)).Should().BeFalse();
        (await deferred.EnterDispatchAsync(CancellationToken.None)).Dispose();
        deferred.Completed(1);
        await deferred.RunAsync(CancellationToken.None);
        await deferred.CloseAsync(CancellationToken.None);
        await deferred.DisposeAsync();

        _timeline.Events.Should().Equal("assign:m1", "offer:m1", "enter", "exit", "completed:1", "run", "close", "dispose");
        deferred.Invoking(d => d.Set(NoObservationSession.Instance)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task The_endpoint_creates_the_session_after_the_hello_ack_runs_it_and_closes_it_once_the_receive_loop_ended()
    {
        using var socket = new FakeSocket(_timeline);
        var session = new RecordingSession(_timeline);
        var factory = new RecordingFactory(_timeline, session);
        var registry = new RecordingRegistry(_timeline);
        socket.Enqueue(StateFrame("m1"));
        socket.Complete();

        await RunSessionAsync(socket, factory, registry);

        factory.InstanceId.Should().Be(Instance);
        factory.SessionId.Should().Be(registry.RegisteredSessionId);
        _timeline.Events.Should().Equal(
            "register", "reserve", "hello-ack", "flush", "create", "run",
            "ack:m1", "assign:m1", "offer:m1", "enter", "sink:state", "exit", "completed:1",
            "peer-close", "run-cancelled", "remove", "close", "dispose");
        factory.Created.Should().Be(factory.Reserved, "the session is created with the generation reserved before the ack");
    }

    [Fact]
    public async Task A_reservation_that_throws_leaves_the_session_working_without_a_reserved_generation()
    {
        using var socket = new FakeSocket(_timeline);
        var factory = new RecordingFactory(_timeline, new RecordingSession(_timeline)) { ReserveFailure = new InvalidOperationException("boom") };
        var registry = new RecordingRegistry(_timeline);
        socket.Enqueue(StateFrame("m1"));
        socket.Complete();

        await RunSessionAsync(socket, factory, registry).WaitAsync(Deadline);

        factory.Created.Should().Be(new ObservationRegistration(Instance, registry.RegisteredSessionId, factory.RegisteredAt, null));
        _timeline.Events.Should().ContainInOrder("register", "reserve", "hello-ack", "flush", "create", "run", "sink:state", "close");
    }

    [Fact]
    public async Task The_grace_counts_from_a_timestamp_taken_right_after_registering()
    {
        using var socket = new FakeSocket(_timeline);
        var factory = new RecordingFactory(_timeline, new RecordingSession(_timeline));
        socket.Complete();

        await RunSessionAsync(socket, factory, new RecordingRegistry(_timeline), new RecordingTime(_timeline)).WaitAsync(Deadline);

        factory.RegisteredAt.Should().Be(RecordingTime.Timestamp);
        factory.Created!.RegisteredAtTimestamp.Should().Be(RecordingTime.Timestamp);
        _timeline.Events.Take(7).Should().Equal("register", "timestamp", "reserve", "hello-ack", "flush", "create", "run");
    }

    [Fact]
    public async Task A_slow_opt_in_resolution_delays_neither_the_hello_ack_nor_pending_commands_and_no_frame_is_read_before_it()
    {
        using var socket = new FakeSocket(_timeline);
        var factory = new RecordingFactory(_timeline, new RecordingSession(_timeline))
        {
            Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        socket.Enqueue(StateFrame("m1"));
        socket.Complete();

        var running = RunSessionAsync(socket, factory, new RecordingRegistry(_timeline));
        await factory.Creating.WaitAsync(Deadline);

        _timeline.Events.Should().Equal("register", "reserve", "hello-ack", "flush", "create");
        factory.Release.TrySetResult();
        await running.WaitAsync(Deadline);
        _timeline.Events.Should().ContainInOrder("create", "run", "ack:m1", "assign:m1");
    }

    [Fact]
    public async Task The_writer_can_ask_whether_the_session_is_still_registered_and_close_the_connection()
    {
        using var socket = new FakeSocket(_timeline);
        var session = new RecordingSession(_timeline);
        var factory = new RecordingFactory(_timeline, session);
        var registry = new RecordingRegistry(_timeline);
        session.OnRun = async ct =>
        {
            registry.Current = registry.RegisteredSessionId;
            var registered = await factory.StillRegistered!(ct);
            registry.Current = Guid.NewGuid();
            var superseded = await factory.StillRegistered!(ct);
            session.Registered = (registered, superseded);
            await factory.CloseConnection!("superseded by a newer session");
        };

        await RunSessionAsync(socket, factory, registry).WaitAsync(Deadline);

        session.Registered.Should().Be((true, false));
        _timeline.Events.Should().ContainInOrder("register", "create", "run", "remove", "close", "dispose");
    }

    [Fact]
    public async Task A_session_closed_while_a_frame_is_in_the_sink_closes_observation_only_after_that_frame_completed()
    {
        using var socket = new FakeSocket(_timeline);
        var session = new RecordingSession(_timeline);
        var factory = new RecordingFactory(_timeline, session);
        var registry = new RecordingRegistry(_timeline);
        var sink = new RecordingSink(_timeline) { HoldState = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        session.OnRun = async _ =>
        {
            await sink.Entered;
            await factory.CloseConnection!("superseded by a newer session");
            await registry.Removed;
            sink.HoldState.TrySetResult();
        };
        socket.Enqueue(StateFrame("m1"));

        await RunSessionAsync(socket, factory, registry, sink: sink).WaitAsync(Deadline);

        _timeline.Events.Should().ContainInOrder("sink:state", "remove", "sink:released", "exit", "completed:1", "close", "dispose");
    }

    [Fact]
    public async Task A_factory_that_throws_leaves_the_adapter_session_working()
    {
        using var socket = new FakeSocket(_timeline);
        var factory = new RecordingFactory(_timeline, new InvalidOperationException("boom"));
        var registry = new RecordingRegistry(_timeline);
        socket.Enqueue(StateFrame("m1"));
        socket.Complete();

        await RunSessionAsync(socket, factory, registry);

        _timeline.Events.Should().Equal("register", "reserve", "hello-ack", "flush", "create", "ack:m1", "sink:state", "peer-close", "remove");
    }

    [Fact]
    public async Task A_close_that_never_finishes_does_not_hold_the_session_end()
    {
        using var socket = new FakeSocket(_timeline);
        var session = new RecordingSession(_timeline) { CloseIgnoresCancellation = true };
        var factory = new RecordingFactory(_timeline, session);
        socket.Complete();

        await RunSessionAsync(socket, factory, new RecordingRegistry(_timeline), new ImmediateTimers()).WaitAsync(Deadline);

        await session.Disposed.WaitAsync(Deadline);
        _timeline.Events.Should().ContainInOrder("remove", "close", "dispose");
    }

    private Task RunSessionAsync(FakeSocket socket, IObservationSessionFactory factory, RecordingRegistry registry,
        TimeProvider? time = null, RecordingSink? sink = null)
    {
        socket.PrependHello(SessionProtocol.Serialize(SessionProtocol.CreateHello(Hello())));
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ISystemClock>(new FixedClock());
        services.AddSingleton<Reeve.Application.Generations.IConfigActionRunner>(new FakeConfigActionRunner());
        services.AddSingleton<IWorkloadSessionRegistry>(registry);
        services.AddSingleton<IWorkloadSessionSink>(sink ?? new RecordingSink(_timeline));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new WorkloadGatewayOptions { ServerPingSeconds = 3600 }));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new WorkloadObservationReplicationOptions()));
        services.AddSingleton(time ?? TimeProvider.System);
        services.AddSingleton<IWorkloadRegistrationFence>(
            sp => new WorkloadRegistrationFence(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(factory);
        var rateLimiter = Substitute.For<IWorkloadHandshakeRateLimiter>();
        rateLimiter.TryAcquireAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);
        services.AddSingleton(rateLimiter);
        var tokenInfo = new WorkloadTokenInfo(Guid.NewGuid(), Instance, "rwt_pre", Now, null, null, IsActive: true);
        var tokens = Substitute.For<IWorkloadTokenService>();
        tokens.ResolveAsync("rwt_test", Arg.Any<CancellationToken>()).Returns(tokenInfo);
        services.AddSingleton(tokens);

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        return WorkloadGatewayEndpoint.RunSessionForTestAsync(context, socket, Instance, "rwt_test", tokenInfo, source: "test",
            CancellationToken.None);
    }

    private sealed class Timeline
    {
        private readonly List<string> _events = [];

        public IReadOnlyList<string> Events
        {
            get { lock (_events) return _events.ToList(); }
        }

        public void Add(string e)
        {
            lock (_events) _events.Add(e);
        }
    }

    private sealed class RecordingSession(Timeline timeline) : IObservationSession
    {
        private readonly TaskCompletionSource _entering = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _buffered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<DateTimeOffset> _receivedAt = [];
        private long _q;

        private readonly List<Func<Task>> _held = [];
        private readonly List<long> _offered = [];

        public IReadOnlyList<long> Offered
        {
            get { lock (_offered) return _offered.ToList(); }
        }

        public bool AssignNothing { get; init; }
        public bool GateWaitsForCancellation { get; init; }

        public int BufferFrames { get; init; }

        public IReadOnlyList<Func<Task>> Held
        {
            get { lock (_held) return _held.ToList(); }
        }
        public bool CloseIgnoresCancellation { get; init; }
        public Func<CancellationToken, Task>? OnRun { get; set; }
        public (bool, bool) Registered { get; set; }
        public Task Entering => _entering.Task;
        public Task Buffered => _buffered.Task;
        public Task Disposed => _disposed.Task;

        public IReadOnlyList<DateTimeOffset> ReceivedAt
        {
            get { lock (_receivedAt) return _receivedAt.ToList(); }
        }

        public long Assign(SessionEnvelope envelope, DateTimeOffset receivedAtUtc)
        {
            timeline.Add($"assign:{envelope.MessageId}");
            lock (_receivedAt) _receivedAt.Add(receivedAtUtc);
            return AssignNothing ? 0 : Interlocked.Increment(ref _q);
        }

        public void Completed(long q)
        {
            if (q != 0) timeline.Add($"completed:{q}");
        }

        public void Abandoned(long q)
        {
            if (q != 0) timeline.Add($"abandoned:{q}");
        }

        public (long Q, StreamId? ResumeId) CheckpointPosition() => (0, null);

        public Task CheckpointNowAsync(CancellationToken ct)
        {
            timeline.Add("checkpoint-now");
            return Task.CompletedTask;
        }

        public ValueTask<bool> TryBufferAsync(SessionEnvelope envelope, long q, Func<Task> dispatch)
        {
            timeline.Add($"offer:{envelope.MessageId}");
            lock (_offered) _offered.Add(q);
            if (envelope.Type is not (SessionFrameType.Snapshot or SessionFrameType.Data)) return new ValueTask<bool>(false);
            lock (_held)
            {
                if (_held.Count >= BufferFrames) return new ValueTask<bool>(false);
                _held.Add(dispatch);
            }

            timeline.Add($"buffered:{envelope.MessageId}");
            _buffered.TrySetResult();
            return new ValueTask<bool>(true);
        }

        public async ValueTask<IDisposable> EnterDispatchAsync(CancellationToken ct)
        {
            _entering.TrySetResult();
            if (GateWaitsForCancellation) await Task.Delay(Timeout.Infinite, ct);
            timeline.Add("enter");
            return new Lease(timeline);
        }

        public async Task RunAsync(CancellationToken ct)
        {
            timeline.Add("run");
            if (OnRun is not null)
            {
                await OnRun(ct);
                return;
            }

            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = ct.Register(() =>
            {
                timeline.Add("run-cancelled");
                cancelled.TrySetResult();
            });
            await cancelled.Task;
        }

        public Task CloseAsync(CancellationToken ct)
        {
            timeline.Add("close");
            return CloseIgnoresCancellation ? Task.Delay(Timeout.Infinite, CancellationToken.None) : Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            timeline.Add("dispose");
            _disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }

        private sealed class Lease(Timeline timeline) : IDisposable
        {
            public void Dispose() => timeline.Add("exit");
        }
    }

    private sealed class RecordingFactory : IObservationSessionFactory
    {
        private readonly Timeline _timeline;
        private readonly IObservationSession? _session;
        private readonly Exception? _failure;

        public RecordingFactory(Timeline timeline, IObservationSession session)
        {
            _timeline = timeline;
            _session = session;
        }

        public RecordingFactory(Timeline timeline, Exception failure)
        {
            _timeline = timeline;
            _failure = failure;
        }

        private readonly TaskCompletionSource _creating = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource? Release { get; init; }
        public Exception? ReserveFailure { get; init; }
        public Task Creating => _creating.Task;
        public Guid InstanceId { get; private set; }
        public Guid SessionId { get; private set; }
        public long RegisteredAt { get; private set; }
        public ObservationRegistration? Reserved { get; private set; }
        public ObservationRegistration? Created { get; private set; }
        public Func<CancellationToken, Task<bool>>? StillRegistered { get; private set; }
        public Func<string, Task>? CloseConnection { get; private set; }

        public Task<ObservationRegistration> ReserveAsync(Guid instanceId, Guid sessionId, long registeredAtTimestamp, CancellationToken ct)
        {
            _timeline.Add("reserve");
            InstanceId = instanceId;
            SessionId = sessionId;
            RegisteredAt = registeredAtTimestamp;
            if (ReserveFailure is not null) throw ReserveFailure;
            Reserved = new ObservationRegistration(instanceId, sessionId, registeredAtTimestamp, 4242);
            return Task.FromResult(Reserved);
        }

        public async Task<IObservationSession> CreateAsync(ObservationRegistration registration,
            Func<CancellationToken, Task<bool>> stillRegistered, Func<string, Task> closeConnection, CancellationToken ct)
        {
            _timeline.Add("create");
            Created = registration;
            StillRegistered = stillRegistered;
            CloseConnection = closeConnection;
            _creating.TrySetResult();
            if (Release is not null) await Release.Task;
            return _failure is not null ? throw _failure : _session!;
        }
    }

    private sealed class RecordingSink(Timeline timeline, bool throwOnState = false) : IWorkloadSessionSink
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource? HoldState { get; init; }

        public bool CancelState { get; init; }
        public Task Entered => _entered.Task;

        public ValueTask OnSnapshotAsync(Guid instanceId, SnapshotPayloadEnvelope snapshot, CancellationToken ct = default)
        {
            timeline.Add("sink:snapshot");
            return ValueTask.CompletedTask;
        }

        public async ValueTask OnDeviceStateAsync(Guid instanceId, DeviceStateMessage state, CancellationToken ct = default)
        {
            timeline.Add("sink:state");
            _entered.TrySetResult();
            if (HoldState is not null)
            {
                await HoldState.Task;
                timeline.Add("sink:released");
            }
            if (CancelState) await Task.Delay(Timeout.Infinite, ct);
            if (throwOnState) throw new InvalidOperationException("sink fault");
        }

        public ValueTask OnDiscoveredDeviceAsync(Guid instanceId, DiscoveredDeviceMessage discovered, CancellationToken ct = default) =>
            ValueTask.CompletedTask;

        public ValueTask OnHealthAsync(Guid instanceId, AdapterHealthMessage health, CancellationToken ct = default) => ValueTask.CompletedTask;

        public ValueTask OnCommandResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken ct = default)
        {
            timeline.Add("sink:command_response");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingRegistry(Timeline timeline) : IWorkloadSessionRegistry
    {
        private readonly TaskCompletionSource _removed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private WorkloadSessionInfo? _info;

        public Task Removed => _removed.Task;

        public Guid RegisteredSessionId { get; private set; }
        public Guid Current { get; set; }

        public ValueTask<WorkloadSessionInfo> RegisterAsync(IWorkloadSessionHandle handle, CancellationToken cancellationToken = default)
        {
            timeline.Add("register");
            RegisteredSessionId = handle.SessionId;
            _info = handle.Info;
            return ValueTask.FromResult(handle.Info);
        }

        public ValueTask<WorkloadSessionInfo?> GetSessionAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<WorkloadSessionInfo?>(_info is null ? null : _info with { SessionId = Current });

        public ValueTask<bool> RemoveAsync(Guid instanceId, Guid sessionId, CancellationToken cancellationToken = default)
        {
            timeline.Add("remove");
            _removed.TrySetResult();
            return ValueTask.FromResult(true);
        }

        public ValueTask FlushPendingCommandsAsync(Guid instanceId, CancellationToken cancellationToken = default)
        {
            timeline.Add("flush");
            return ValueTask.CompletedTask;
        }

        public event Action<WorkloadSessionInfo>? LocalSessionOpened { add { } remove { } }
        public event Action<WorkloadSessionInfo>? LocalSessionClosed { add { } remove { } }
        public ValueTask<AdapterSessionLocation> LocateAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<AdapterSessionLocation>(new AdapterSessionLocation.Nowhere());
        public ValueTask<bool> IsOnlineAsync(Guid instanceId, CancellationToken cancellationToken = default) => ValueTask.FromResult(false);
        public ValueTask<IReadOnlyList<WorkloadSessionInfo>> GetAllAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<WorkloadSessionInfo>>([]);
        public ValueTask TouchAsync(Guid instanceId, Guid sessionId, DateTimeOffset activityUtc, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
        public ValueTask<WorkloadCommandDispatch> SendCommandAsync(Guid instanceId, AdapterCommand command, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(WorkloadCommandDispatch.NoSession);
        public ValueTask<WorkloadCommandAwaitOutcome> SendCommandAndAwaitAsync(Guid instanceId, AdapterCommand command, TimeSpan timeout,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(WorkloadCommandAwaitOutcome.NoSession);
        public ValueTask<bool> SendFrameAsync(Guid instanceId, SessionEnvelope envelope, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(false);
        public ValueTask<WorkloadSessionLocality> GetLocalityAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(WorkloadSessionLocality.NoSession);
    }

    private sealed class FixedClock : ISystemClock
    {
        public DateTimeOffset UtcNow => Now;
    }

    private sealed class RecordingTime(Timeline timeline) : TimeProvider
    {
        public const long Timestamp = 424_242;

        public override long GetTimestamp()
        {
            timeline.Add("timestamp");
            return Timestamp;
        }
    }

    private sealed class ImmediateTimers : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero, period);
    }

    private sealed class FakeSocket(Timeline timeline) : WebSocket
    {
        private readonly Channel<string?> _inbound = Channel.CreateUnbounded<string?>();
        private string? _hello;

        public void PrependHello(string frame) => _hello = frame;
        public void Enqueue(string frame) => _inbound.Writer.TryWrite(frame);
        public void Complete() => _inbound.Writer.TryWrite(null);

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public override void Dispose() { }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var frame = Interlocked.Exchange(ref _hello, null) ?? await _inbound.Reader.ReadAsync(cancellationToken);
            if (frame is null)
            {
                timeline.Add("peer-close");
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            }

            var bytes = Encoding.UTF8.GetBytes(frame);
            bytes.CopyTo(buffer.Array!, buffer.Offset);
            return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage,
            CancellationToken cancellationToken)
        {
            var parsed = SessionProtocol.Parse(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
            if (parsed.Envelope is { Type: SessionFrameType.HelloAck }) timeline.Add("hello-ack");
            if (parsed.Envelope is { Type: SessionFrameType.Ack } ack &&
                SessionProtocol.TryReadPayload<AckFrame>(ack) is { IsSuccess: true, Payload: { } frame })
                timeline.Add($"ack:{frame.AckedMessageId}");
            return Task.CompletedTask;
        }
    }
}
