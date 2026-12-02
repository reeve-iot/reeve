using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Update;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class PluginRollLocalTurnQueueTests : IDisposable
{
    private const string Type = "com.example.sink";
    private const string Other = "com.example.lamp";
    private const string Me = "replica-leader";
    private const string Target = "2.0.0";
    private const string Repo = "repo-1";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly Guid _intent = Guid.NewGuid();
    private readonly ReplicaProcessIdentity _process = new(Identity());
    private readonly InMemoryPluginRollTurns _db = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly IHostApplicationLifetime _lifetime = Substitute.For<IHostApplicationLifetime>();
    private readonly IPluginInstallActivator _activator = Substitute.For<IPluginInstallActivator>();
    private readonly IPluginRuntimeState _state = Substitute.For<IPluginRuntimeState>();
    private readonly PluginRollTurnsInFlight _inFlight = new();
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
    private readonly Dictionary<string, TypeRuntimeState> _current = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CancellationToken> _activationTokens = [];
    private PluginRollTurnRunner? _runner;

    public PluginRollLocalTurnQueueTests()
    {
        _lifetime.ApplicationStopping.Returns(_stopping.Token);
        foreach (var type in new[] { Type, Other })
        {
            _db.AdoptAsync(type, _intent, Target, null, default).GetAwaiter().GetResult();
            _current[type] = State(type, "1.0.0");
        }

        _state.Read(Arg.Any<string>()).Returns(call =>
        {
            lock (_current)
            {
                return _current[call.Arg<string>()];
            }
        });
        ActivateWith(_ => Task.FromResult(Succeeded()));
    }

    public void Dispose() => _stopping.Dispose();

    [Fact]
    public async Task One_task_per_type_and_intent_a_second_request_is_dropped()
    {
        var (reached, release) = HangTheActivationOf(Type);
        var queue = Build();

        queue.TryEnqueue(TurnFor(Type, _intent)).Should().BeTrue();
        await reached.WaitAsync(Wait);

        queue.TryEnqueue(TurnFor(Type, _intent)).Should().BeFalse("that turn is running");
        queue.TryEnqueue(TurnFor(Type.ToUpperInvariant(), _intent)).Should().BeFalse("the type is folded");
        var another = Guid.NewGuid();
        queue.TryEnqueue(TurnFor(Type, another)).Should().BeTrue("another update is another key");

        release.SetResult(Succeeded());
        await EndOf(queue, Type, _intent);
        await EndOf(queue, Type, another);
        queue.Running(Type, _intent).Should().BeNull("the key is free once its turn ended");
        queue.TryEnqueue(TurnFor(Type, _intent)).Should().BeTrue();
        await EndOf(queue, Type, _intent);
    }

    [Fact]
    public async Task A_turn_that_names_no_update_is_not_queued()
    {
        var queue = Build();

        queue.TryEnqueue(new PluginInstallEvent(Repo, Type, Target, "Native", Me, Me, IntentId: null)).Should().BeFalse();

        await _activator.DidNotReceiveWithAnyArgs().EnsureLocalAndActivateAsync(default!, default);
    }

    [Fact]
    public async Task A_hung_turn_blocks_only_its_own_key()
    {
        var (reached, release) = HangTheActivationOf(Type);
        var queue = Build();

        queue.TryEnqueue(TurnFor(Type, _intent)).Should().BeTrue();
        await reached.WaitAsync(Wait);
        queue.TryEnqueue(TurnFor(Other, _intent)).Should().BeTrue();
        await EndOf(queue, Other, _intent);

        var other = await _db.ReadAsync(Other, default);
        other!.Released.Should().BeTrue();
        other.Outcome.Should().Be("succeeded");
        (await _db.ReadAsync(Type, default))!.Live.Should().BeTrue("the hung turn still holds its own row");

        release.SetResult(Succeeded());
        await EndOf(queue, Type, _intent);
    }

    [Fact]
    public async Task A_leadership_loss_mid_turn_does_not_cancel_it()
    {
        var (reached, release) = HangTheActivationOf(Type);
        var queue = Build();
        using var tenure = new CancellationTokenSource();

        queue.TryEnqueue(TurnFor(Type, _intent)).Should().BeTrue();
        await reached.WaitAsync(Wait);
        await tenure.CancelAsync();
        release.SetResult(Succeeded());
        await EndOf(queue, Type, _intent);

        _activationTokens.Should().ContainSingle().Which.CanBeCanceled.Should().BeFalse("the turn runs on no caller's token");
        var row = await _db.ReadAsync(Type, default);
        row!.Released.Should().BeTrue();
        row.Outcome.Should().Be("succeeded");
    }

    [Fact]
    public async Task The_leaders_turn_runs_once_boot_has_finished()
    {
        var records = NewRecords(booted: false);
        var queue = Build(records, _state);
        var turn = TurnFor(Type, _intent);

        queue.TryEnqueue(turn).Should().BeTrue();
        records.MarkBootFinished();
        await EndOf(queue, Type, _intent);

        await _activator.Received(1).EnsureLocalAndActivateAsync(turn, Arg.Any<CancellationToken>());
        (await _db.ReadAsync(Type, default))!.Outcome.Should().Be("succeeded");
    }

    [Fact]
    public async Task The_leaders_turn_does_not_start_before_boot_has_finished()
    {
        var records = NewRecords(booted: false);
        Build(records, _state);
        var turn = TurnFor(Type, _intent);

        var run = _runner!.RunAsync(turn);

        run.IsCompleted.Should().BeFalse("the turn waits for boot");
        await _activator.DidNotReceiveWithAnyArgs().EnsureLocalAndActivateAsync(default!, default);
        (await _db.ReadAsync(Type, default))!.ReplicaId.Should().BeNull("no turn was claimed before boot");

        records.MarkBootFinished();
        await run.WaitAsync(Wait);

        await _activator.Received(1).EnsureLocalAndActivateAsync(turn, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_leaders_turn_returns_when_stopping_ends_the_wait_for_boot()
    {
        var queue = Build(booted: false);

        queue.TryEnqueue(TurnFor(Type, _intent)).Should().BeTrue();
        var turn = queue.Running(Type, _intent)!;

        await _stopping.CancelAsync();
        await turn.WaitAsync(Wait);

        await _activator.DidNotReceiveWithAnyArgs().EnsureLocalAndActivateAsync(default!, default);
        (await _db.ReadAsync(Type, default))!.ReplicaId.Should().BeNull("no turn was claimed");
        queue.Running(Type, _intent).Should().BeNull();
    }

    [Fact]
    public async Task A_single_replica_walk_runs_its_own_turn_in_process()
    {
        var queue = Build();
        var turn = TurnFor(Type, _intent);

        queue.TryEnqueue(turn).Should().BeTrue();
        await EndOf(queue, Type, _intent);

        await _activator.Received(1).EnsureLocalAndActivateAsync(turn, Arg.Any<CancellationToken>());
        var row = await _db.ReadAsync(Type, default);
        row!.ReplicaId.Should().Be(Me);
        row.Released.Should().BeTrue();
        row.Outcome.Should().Be("succeeded");
        await _state.Received().PublishNowAsync(Type, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_leaders_own_state_reaches_its_own_report_store()
    {
        var bus = new FakeClusterBus();
        var records = NewRecords(booted: true);
        records.ReplaceTargetable([Type]);
        using var reporter = new ModuleSwapReporter(
            bus, Identity(), _process, Substitute.For<IWorkloadClock>(), records,
            new FakeTargetableTypes(Type),
            new FakeTimeProvider(), Options.Create(new PluginsOptions()), NullLogger<ModuleSwapReporter>.Instance);
        using var coordinator = new ModuleSwapCoordinator(
            bus, Identity(), reporter, Substitute.For<IWorkloadUpdateWalkTrigger>(), Substitute.For<IWorkloadClock>(),
            Substitute.For<IServiceScopeFactory>(), NullLogger<ModuleSwapCoordinator>.Instance,
            Substitute.For<IPluginRollCensus>(), Substitute.For<IOwnershipCoordinationMode>());
        ActivateWith(_ =>
        {
            RunTypeAt(records, Target);
            return Task.FromResult(Succeeded());
        });
        var queue = Build(records, reporter);

        queue.TryEnqueue(TurnFor(Type, _intent)).Should().BeTrue();
        await EndOf(queue, Type, _intent);

        (await _db.ReadAsync(Type, default))!.Outcome.Should().Be("succeeded");
        var report = coordinator.ReadReport(Me, Type, _process.Local.ProcessId);
        report.Should().NotBeNull("the bus never hands a replica its own publish");
        report!.Version.Should().Be(Target);
        report.State.Should().Be(ReplicaTypeState.LoadedAt);
    }

    [Fact]
    public async Task Shutdown_lets_the_leaders_own_turn_release_its_row()
    {
        var (reached, release) = HangTheActivationOf(Type);
        var queue = Build();
        var time = new FakeTimeProvider();
        var drain = new PluginRollTurnDrain(
            _inFlight, Options.Create(new PluginRollOptions()), new PluginRollMonotonicClock(time),
            NullLogger<PluginRollTurnDrain>.Instance);

        queue.TryEnqueue(TurnFor(Type, _intent)).Should().BeTrue();
        await reached.WaitAsync(Wait);
        await _stopping.CancelAsync();
        var stop = drain.StopAsync(CancellationToken.None);
        stop.IsCompleted.Should().BeFalse("the turn has not released yet and the drain clock does not move");

        release.SetResult(Succeeded());
        await stop.WaitAsync(Wait);

        var row = await _db.ReadAsync(Type, default);
        row!.Released.Should().BeTrue();
        row.Outcome.Should().Be("succeeded");
    }

    private static Task EndOf(PluginRollLocalTurnQueue queue, string type, Guid intentId) =>
        (queue.Running(type, intentId) ?? Task.CompletedTask).WaitAsync(Wait);

    private static TypeRuntimeState State(string type, string? version) =>
        new(type, ReplicaTypeState.LoadedAt, version, SafeModeCause.Off, []);

    private static ActivationOutcome Succeeded() => new(Target, ActivationVerdict.Succeeded, null, [], "activated");

    private static PluginInstallEvent TurnFor(string type, Guid intentId) => new(Repo, type, Target, "Native", Me, Me, intentId);

    private void ActivateWith(Func<PluginInstallEvent, Task<ActivationOutcome>> activate) =>
        _activator.EnsureLocalAndActivateAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var turn = call.Arg<PluginInstallEvent>();
                lock (_activationTokens)
                {
                    _activationTokens.Add(call.Arg<CancellationToken>());
                }

                lock (_current)
                {
                    _current[turn.PluginTypeId] = State(turn.PluginTypeId, Target);
                }

                return activate(turn);
            });

    private (Task Reached, TaskCompletionSource<ActivationOutcome> Release) HangTheActivationOf(string type)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ActivationOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        ActivateWith(turn =>
        {
            if (!string.Equals(turn.PluginTypeId, type, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(Succeeded());
            }

            reached.TrySetResult();
            return release.Task;
        });
        return (reached.Task, release);
    }

    private void RunTypeAt(PluginRuntimeRecords records, string version)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(Type);
        _registry.TryRegister(factory, PluginFactoryOrigin.HotNativeInstall, version).Should().BeTrue();
        records.SetFinal(Guid.NewGuid(), Type, version, InstanceStatus.Running);
    }

    private static IReplicaIdentity Identity()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(Me);
        return identity;
    }

    private PluginRuntimeRecords NewRecords(bool booted)
    {
        var records = new PluginRuntimeRecords(
            _registry, new NativeBootLedger(), new SafeModeState(false, null), Identity(), _process,
            Substitute.For<ISystemClock>(), _lifetime);
        if (booted)
        {
            records.MarkBootFinished();
        }

        return records;
    }

    private PluginRollLocalTurnQueue Build(bool booted = true) => Build(NewRecords(booted), _state);

    private PluginRollLocalTurnQueue Build(PluginRuntimeRecords records, IPluginRuntimeState state)
    {
        PluginRollTurnRunner? runner = null;
        var broadcaster = new PluginInstallBroadcaster(
            replicaIdentity: Identity(),
            lockProvider: new FreeLocks(),
            activator: _activator,
            logger: NullLogger<PluginInstallBroadcaster>.Instance,
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            clusterBus: new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus(),
            runtimeRecords: records,
            turnRunner: new Lazy<PluginRollTurnRunner>(() => runner!),
            installGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight());
        runner = new PluginRollTurnRunner(
            Identity(), records, broadcaster, _activator, state, _db, Substitute.For<IPluginVersionPruner>(), _inFlight,
            Options.Create(new PluginRollOptions()), new PluginRollMonotonicClock(new FakeTimeProvider()),
            NullLogger<PluginRollTurnRunner>.Instance);
        _runner = runner;
        return new PluginRollLocalTurnQueue(runner, NullLogger<PluginRollLocalTurnQueue>.Instance);
    }

    private sealed class FreeLocks : IClusterMutexProvider
    {
        public Task<IClusterMutex?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<IClusterMutex?>(new Held());

        private sealed class Held : IClusterMutex
        {
            public string Key => "free";

            public string Token => "free";

            public CancellationToken Lost => CancellationToken.None;

            public TimeSpan RemainingValidity { get; set; } = TimeSpan.FromSeconds(27);

            public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
