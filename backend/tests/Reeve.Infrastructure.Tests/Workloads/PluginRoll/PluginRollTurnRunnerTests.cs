using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.PluginAbstractions;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class PluginRollTurnRunnerTests : IDisposable
{
    private const string Type = "com.example.sink";
    private const string Me = "replica-b";
    private const string Target = "2.0.0";
    private const string Repo = "aaaaaaaa-0000-0000-0000-000000000001";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private readonly Guid _intent = Guid.NewGuid();
    private readonly InMemoryPluginRollTurns _db = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(120));
    private readonly RecordingTurns _turns;
    private readonly List<string> _log = [];
    private readonly Reeve.Infrastructure.Tests.Plugins.RecordingLogger<PluginRollTurnRunner> _runnerLog = new();

    private List<string> TurnSteps => _log.Where(entry => entry != "prune").ToList();
    private readonly StubLifetime _lifetime = new();
    private readonly KeyedLocks _locks = new();
    private readonly CountingTimeProvider _time = new();
    private readonly IPluginInstallActivator _activator = Substitute.For<IPluginInstallActivator>();
    private readonly IPluginRuntimeState _state = Substitute.For<IPluginRuntimeState>();
    private readonly PluginRollTurnsInFlight _inFlight = new();
    private readonly IPluginVersionPruner Pruner = Substitute.For<IPluginVersionPruner>();
    private readonly PluginRuntimeRecords _records;
    private PluginRegistry _registry = null!;
    private readonly PluginInstallBroadcaster _broadcaster;
    private TypeRuntimeState _current = State(ReplicaTypeState.LoadedAt, "1.0.0");

    public PluginRollTurnRunnerTests()
    {
        _turns = new RecordingTurns(_db, Note);
        _db.AdoptAsync(Type, _intent, Target, null, default).GetAwaiter().GetResult();
        _state.Read(Type).Returns(_ => _current);
        _state.PublishNowAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Note("publish");
                return Task.CompletedTask;
            });
        _activator.EnsureLocalAndActivateAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Note("activate");
                _current = State(ReplicaTypeState.LoadedAt, Target);
                return Succeeded();
            });
        Pruner.PruneAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Note("prune");
                return Task.CompletedTask;
            });
        _records = NewRecords();
        _records.MarkBootFinished();
        _broadcaster = Build(_records);
    }

    private readonly List<string> _cleanup = [];

    public void Dispose()
    {
        _lifetime.Dispose();
        foreach (var dir in _cleanup)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task A_turn_for_another_replica_is_ignored_before_the_lock()
    {
        await _broadcaster.ProcessMessageAsync(TurnFor("replica-c"), default);

        _locks.Requested.Should().BeEmpty();
        _log.Should().BeEmpty();
    }

    [Fact]
    public async Task A_targeted_event_without_an_intent_is_dropped()
    {
        await _broadcaster.ProcessMessageAsync(
            new PluginInstallEvent(Repo, Type, Target, "Native", "leader", Me, IntentId: null), default);

        _locks.Requested.Should().BeEmpty();
        _log.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stopping_replica_declines_its_turn()
    {
        _lifetime.Stop();

        await _broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        _locks.Requested.Should().BeEmpty();
        _log.Should().BeEmpty();
    }

    [Fact]
    public async Task A_replica_that_starts_stopping_while_its_turn_waits_for_the_lock_claims_nothing()
    {
        _locks.OnAcquire = _lifetime.Stop;

        await _broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        _log.Should().BeEmpty();
        (await _db.ReadAsync(Type, default))!.ReplicaId.Should().BeNull("no turn was claimed");
        _inFlight.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_turn_waits_for_boot_and_returns_when_stopping_ends_the_wait()
    {
        var broadcaster = Build(NewRecords());

        var turn = broadcaster.ProcessMessageAsync(TurnFor(Me), default);
        turn.IsCompleted.Should().BeFalse("the turn waits for boot");

        _lifetime.Stop();
        await turn.WaitAsync(TimeSpan.FromSeconds(10));

        _locks.Requested.Should().BeEmpty();
        _log.Should().BeEmpty();
    }

    [Fact]
    public async Task A_turn_waiting_for_boot_runs_once_boot_has_finished()
    {
        var records = NewRecords();
        var broadcaster = Build(records);

        var turn = broadcaster.ProcessMessageAsync(TurnFor(Me), default);
        records.MarkBootFinished();
        await turn.WaitAsync(TimeSpan.FromSeconds(10));

        TurnSteps.Should().Equal("claim", "activate", "release:succeeded", "publish");
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("declined")]
    public async Task A_busy_lock_or_a_declined_version_returns_before_the_claim(string why)
    {
        var broadcaster = _broadcaster;
        if (why == "busy")
        {
            _locks.Hold($"plugin-install-broadcast:{Me}:{Repo}:{Type}");
        }
        else
        {
            broadcaster = Build(_records, ScopeFactoryWithInstallation(Type, "1.0.0"));
        }

        await broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        _log.Should().BeEmpty();
    }

    [Theory]
    [InlineData(ReplicaTypeState.LoadedAt, Target, SafeModeCause.Off)]
    [InlineData(ReplicaTypeState.LoadedAtNeedsRestart, Target, SafeModeCause.Off)]
    [InlineData(ReplicaTypeState.RegisteredAtNothingRunning, Target, SafeModeCause.Off)]
    [InlineData(ReplicaTypeState.NotRegistered, null, SafeModeCause.Manual)]
    [InlineData(ReplicaTypeState.NotRegistered, null, SafeModeCause.AutoAfterBootFailures)]
    public async Task A_replica_already_in_a_skipped_state_republishes_and_returns_without_claiming_or_reloading(
        ReplicaTypeState state, string? version, SafeModeCause safeMode)
    {
        _current = new TypeRuntimeState(Type, state, version, safeMode, []);

        await _broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        _log.Should().Equal("publish");
    }

    [Fact]
    public async Task A_state_read_fault_at_the_skip_does_not_skip()
    {
        var reads = 0;
        _current = State(ReplicaTypeState.LoadedAt, Target);
        _state.Read(Type).Returns(_ => ++reads == 1 ? throw new InvalidOperationException("unreadable") : _current);

        await _broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        _log.Should().Equal("claim", "activate", "release:succeeded", "publish");
    }

    [Fact]
    public async Task A_halted_walks_turn_is_refused_by_the_claim_and_reloads_nothing()
    {
        var earlier = Guid.NewGuid();
        await _db.ClaimAsync(Type, _intent, Target, "replica-a", earlier, default);
        await _db.ReleaseAsync(Type, _intent, earlier, "replica-a", TurnOutcome.Failed, "it broke", Guid.NewGuid(), default);
        var halted = await _db.ReadAsync(Type, default);

        await _broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        _log.Should().Equal("claim");
        var row = await _db.ReadAsync(Type, default);
        row!.Halted.Should().BeTrue();
        row.HaltId.Should().Be(halted!.HaltId);
        row.TurnId.Should().Be(earlier);
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("another intent's row")]
    public async Task An_unclaimable_turn_returns_without_reloading(string why)
    {
        var turn = TurnFor(Me);
        if (why == "throws")
        {
            _turns.ClaimFault = new InvalidOperationException("database down");
        }
        else
        {
            turn = turn with { IntentId = Guid.NewGuid() };
        }

        await _broadcaster.ProcessMessageAsync(turn, default);

        _log.Should().Equal("claim");
        _turns.ReleaseCalls.Should().Be(0);
    }

    [Fact]
    public async Task The_claim_names_this_replica_and_the_turn_runs_inside_the_ambient_turn()
    {
        PluginRollTurnHandle? during = null;
        var finishedDuring = true;
        _activator.EnsureLocalAndActivateAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                during = PluginRollAmbientTurn.Current;
                finishedDuring = during?.Finished ?? true;
                _current = State(ReplicaTypeState.LoadedAt, Target);
                return Succeeded();
            });

        await _broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        var row = await _db.ReadAsync(Type, default);
        row!.ReplicaId.Should().Be(Me);
        during.Should().NotBeNull();
        finishedDuring.Should().BeFalse();
        during!.IntentId.Should().Be(_intent);
        during.TurnId.Should().Be(row.TurnId);
        during.PluginTypeId.Should().Be(Type);
        during.Finished.Should().BeTrue("the handle ends with the turn");
    }

    [Fact]
    public async Task The_claim_is_released_when_the_activation_throws()
    {
        _activator.EnsureLocalAndActivateAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("the loader exploded"));

        await _broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        var row = await _db.ReadAsync(Type, default);
        row!.Released.Should().BeTrue();
        row.Outcome.Should().Be("failed");
        row.OutcomeReason.Should().Contain("the loader exploded");
        row.Halted.Should().BeTrue();
    }

    [Fact]
    public async Task The_final_state_is_published_after_the_release()
    {
        await _broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        TurnSteps.Should().Equal("claim", "activate", "release:succeeded", "publish");
    }

    [Fact]
    public async Task A_succeeded_turn_prunes_after_the_release_and_the_publish_naming_the_version_it_replaced()
    {
        await _broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        _log.Should().Equal("claim", "activate", "release:succeeded", "publish", "prune");
        await Pruner.Received(1).PruneAsync(Guid.Parse(Repo), Type, Target, "1.0.0", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_turn_that_does_not_succeed_prunes_nothing()
    {
        _activator.EnsureLocalAndActivateAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(Succeeded());

        await _broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        _log.Should().NotContain("prune", "a replica that still lags runs the code the older directories hold");
    }

    [Fact]
    public async Task A_replica_that_ran_nothing_before_the_turn_replaces_nothing_and_prunes_nothing()
    {
        _current = new TypeRuntimeState(Type, ReplicaTypeState.NotRegistered, null, SafeModeCause.Off, []);

        await _broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        _log.Should().NotContain("prune");
    }

    [Fact]
    public async Task A_did_not_run_activation_releases_did_not_run_with_its_reason_and_no_halt()
    {
        _activator.EnsureLocalAndActivateAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(ActivationOutcome.NotRun(Target, DidNotRunReason.NotReady, "the module host is not ready yet"));

        await _broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        var row = await _db.ReadAsync(Type, default);
        row!.Released.Should().BeTrue();
        row.Outcome.Should().Be("did_not_run");
        row.OutcomeReason.Should().Contain("the module host is not ready yet");
        row.Halted.Should().BeFalse();
    }

    [Fact]
    public async Task A_succeeded_activation_whose_replica_still_lags_releases_failed_naming_the_state()
    {
        _activator.EnsureLocalAndActivateAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(Succeeded());

        await _broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        var row = await _db.ReadAsync(Type, default);
        row!.Outcome.Should().Be("failed");
        row.OutcomeReason.Should().Contain("loaded at 1.0.0");
        row.Halted.Should().BeTrue();
    }

    [Fact]
    public async Task A_turn_longer_than_two_leases_keeps_renewing()
    {
        var activation = HangTheActivation();

        var turn = _broadcaster.ProcessMessageAsync(TurnFor(Me), default);
        for (var step = 0; step < 7; step++)
        {
            await StepAsync();
        }

        var row = await _db.ReadAsync(Type, default);
        row!.Live.Should().BeTrue("seventy seconds into a thirty-second lease, the turn still holds it");
        _turns.Renewals.Should().Be(7);

        activation.SetResult(Succeeded());
        await turn.WaitAsync(TimeSpan.FromSeconds(10));
        (await _db.ReadAsync(Type, default))!.Halted.Should().BeFalse();
    }

    [Fact]
    public async Task A_turn_that_hangs_stops_renewing_at_the_budget_and_leaves_an_expired_unreleased_row()
    {
        var activation = HangTheActivation();

        var turn = _broadcaster.ProcessMessageAsync(TurnFor(Me), default);
        for (var step = 0; step < 30; step++)
        {
            await StepAsync();
        }

        _turns.LastRenewal.Should().Be(RenewResult.BudgetSpent);
        var renewals = _turns.Renewals;
        (await _runnerLog.WaitForAsync("stopped renewing", TimeSpan.FromSeconds(10))).Should().NotBeNull("a spent budget ends the loop");
        (await _time.WaitForTimerAsync(TimeSpan.Zero)).Should().BeFalse("the ended loop parked no further wait");
        _time.Advance(TimeSpan.FromSeconds(60));
        _db.Advance(TimeSpan.FromSeconds(60));
        _turns.Renewals.Should().Be(renewals);

        var row = await _db.ReadAsync(Type, default);
        row!.Released.Should().BeFalse();
        row.Live.Should().BeFalse();
        row.Halted.Should().BeTrue();

        activation.SetResult(Succeeded());
        await turn.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_release_that_fails_is_retried_once()
    {
        _turns.ReleaseFailures = 1;

        await _broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        _turns.ReleaseCalls.Should().Be(2);
        (await _db.ReadAsync(Type, default))!.Outcome.Should().Be("succeeded");
    }

    [Fact]
    public async Task A_release_that_fails_twice_is_not_tried_a_third_time_and_the_state_is_still_published()
    {
        _turns.ReleaseFailures = 5;

        await _broadcaster.ProcessMessageAsync(TurnFor(Me), default);

        _turns.ReleaseCalls.Should().Be(2);
        (await _db.ReadAsync(Type, default))!.Released.Should().BeFalse();
        TurnSteps.Should().EndWith("publish");
    }

    [Fact]
    public async Task A_renewal_that_throws_as_the_turn_ends_still_releases_and_publishes()
    {
        var activation = HangTheActivation();
        _turns.RenewHangsThenThrows = true;

        var turn = _broadcaster.ProcessMessageAsync(TurnFor(Me), default);
        (await _time.WaitForTimerAsync(TimeSpan.FromSeconds(10))).Should().BeTrue("the loop waits for its first renewal");
        _db.Advance(Interval);
        _time.Advance(Interval);
        (await _turns.WaitForRenewalStartAsync(TimeSpan.FromSeconds(10))).Should().BeTrue("the renewal is in flight");

        activation.SetResult(Succeeded());
        await turn.WaitAsync(TimeSpan.FromSeconds(10));

        var row = await _db.ReadAsync(Type, default);
        row!.Released.Should().BeTrue();
        row.Outcome.Should().Be("succeeded");
        TurnSteps.Should().EndWith("publish");
    }

    [Fact]
    public async Task A_turn_holds_the_types_activation_gate_so_a_plain_apply_of_the_same_type_waits()
    {
        var activation = HangTheActivation();

        var turn = _broadcaster.ProcessMessageAsync(TurnFor(Me), default);
        await _time.WaitForTimerAsync(TimeSpan.FromSeconds(10));
        var plain = _broadcaster.ApplyInstallAsync(new PluginInstallEvent(Repo, Type, Target, "Native", "leader"), default);

        plain.IsCompleted.Should().BeFalse("two activations of one type never run together");
        activation.SetResult(Succeeded());
        await turn.WaitAsync(TimeSpan.FromSeconds(10));
        (await plain.WaitAsync(TimeSpan.FromSeconds(10))).Should().NotBeNull();
    }

    [Fact]
    public async Task A_turn_is_in_flight_from_its_claim_to_its_release()
    {
        var activation = HangTheActivation();

        var turn = _broadcaster.ProcessMessageAsync(TurnFor(Me), default);
        await _time.WaitForTimerAsync(TimeSpan.FromSeconds(10));
        _inFlight.Count.Should().Be(1);
        var drained = _inFlight.WhenEmpty;
        drained.IsCompleted.Should().BeFalse();

        activation.SetResult(Succeeded());
        await turn.WaitAsync(TimeSpan.FromSeconds(10));
        await drained.WaitAsync(TimeSpan.FromSeconds(10));
        _inFlight.Count.Should().Be(0);
        (await _db.ReadAsync(Type, default))!.Released.Should().BeTrue();
    }

    private const string NativeBlock = "com.example.sink.block";

    [Fact]
    public async Task A_roll_turn_swaps_equal_native_blocks_after_its_reloads_and_names_the_swap_in_its_release()
    {
        var turn = NativeSwapTurn(new CallResult.Ok(Target));

        await Build(_records, activator: turn.Installer).ProcessMessageAsync(TurnFor(Me), default);

        turn.AtReload.Should().BeSameAs(turn.Booted, "the blocks are written after the reloads");
        turn.Blocks.Find(NativeBlock).Should().BeSameAs(turn.Incoming);
        var row = await _db.ReadAsync(Type, default);
        row!.Outcome.Should().Be("succeeded");
        row.OutcomeReason.Should().Contain("blocks swapped live");
    }

    [Fact]
    public async Task A_roll_turn_whose_reload_failed_keeps_the_blocks_without_promising_a_restart()
    {
        var turn = NativeSwapTurn(new CallResult.Failed("the reload threw", Target));

        await Build(_records, activator: turn.Installer).ProcessMessageAsync(TurnFor(Me), default);

        turn.Blocks.Find(NativeBlock).Should().BeSameAs(turn.Booted);
        (await _db.ReadAsync(Type, default))!.Outcome.Should().Be("failed");
        _records.Read(Type).Blocks!.Describe().Should().StartWith("blocks not swapped:").And.NotContain("restart");
    }

    private NativeSwapFixture NativeSwapTurn(CallResult reload)
    {
        var dir = Path.Combine(Path.GetTempPath(), "reeve-roll-native-swap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _cleanup.Add(dir);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName),
            $$"""{"pluginTypeId":"{{Type}}","loader":"native","dllAssetName":"plugin.dll","version":"{{Target}}"}""");
        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(Guid.Parse(Repo), Target, Arg.Any<CancellationToken>()).Returns(Task.FromResult(dir));

        var blocks = new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], []);
        var booted = Reeve.Infrastructure.Tests.Plugins.TestBlockFactory.Int(NativeBlock, "Count");
        var incoming = Reeve.Infrastructure.Tests.Plugins.TestBlockFactory.Int(NativeBlock, "Count");
        blocks.ReplaceOwnedBlocks(Type, [booted]);
        var native = Substitute.For<INativePluginTypeRegistrar>();
        native.RegisterFromDirectoryAsync(dir, Target, Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                RegisterBeforeTheInstall(Target);
                return new NativeRegisterOutcome(true, Type, null)
                {
                    Result = new CallResult.Ok(Target),
                    Blocks = new NativeBlockSwap(Type, Target, [incoming], BootOnlyPartKinds.WorkflowBlocks, blocks,
                        new NativeBootLedger(), _records, NullLogger.Instance),
                };
            });

        var running = Guid.NewGuid();
        var instances = Substitute.For<IPluginInstanceManager>();
        instances.GetRunningInstanceIds(Type).Returns(new[] { running });
        var fixture = new NativeSwapFixture(blocks, booted, incoming);
        instances.ReloadPluginInstanceWithResultAsync(running, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                fixture.AtReload = blocks.Find(NativeBlock);
                return reload;
            });
        _state.Read(Type).Returns(_ => _records.Read(Type));

        fixture.Installer = new WasmHotInstaller(
            Substitute.For<Reeve.Infrastructure.Plugins.Wasm.IWasmRegistrar>(), instances,
            Substitute.For<Reeve.Application.Automations.IAutomationTriggerReloader>(),
            new Reeve.Tests.Shared.Fakes.FakeEnabledPluginInstanceIds(), rePull, native,
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]),
                timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            Substitute.For<IServiceScopeFactory>(), Substitute.For<IPluginRollFenceCheck>(),
            NullLogger<WasmHotInstaller>.Instance, _records);
        return fixture;
    }

    private sealed class NativeSwapFixture(
        Reeve.Infrastructure.Automations.WorkflowBlockRegistry blocks,
        ReeveWorkflow.Abstractions.IWorkflowBlockFactory booted,
        ReeveWorkflow.Abstractions.IWorkflowBlockFactory incoming)
    {
        public Reeve.Infrastructure.Automations.WorkflowBlockRegistry Blocks { get; } = blocks;
        public ReeveWorkflow.Abstractions.IWorkflowBlockFactory Booted { get; } = booted;
        public ReeveWorkflow.Abstractions.IWorkflowBlockFactory Incoming { get; } = incoming;
        public ReeveWorkflow.Abstractions.IWorkflowBlockFactory? AtReload { get; set; }
        public WasmHotInstaller Installer { get; set; } = null!;
    }

    private static TypeRuntimeState State(ReplicaTypeState state, string? version) =>
        new(Type, state, version, SafeModeCause.Off, []);

    private static ActivationOutcome Succeeded() =>
        new(Target, ActivationVerdict.Succeeded, null, [], "activated");

    private PluginInstallEvent TurnFor(string replicaId) => new(Repo, Type, Target, "Native", "leader", replicaId, _intent);

    private void Note(string entry)
    {
        lock (_log)
        {
            _log.Add(entry);
        }
    }

    private TaskCompletionSource<ActivationOutcome> HangTheActivation()
    {
        var activation = new TaskCompletionSource<ActivationOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        _activator.EnsureLocalAndActivateAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _current = State(ReplicaTypeState.LoadedAt, Target);
                return activation.Task;
            });
        return activation;
    }

    private async Task StepAsync()
    {
        (await _time.WaitForTimerAsync(TimeSpan.FromSeconds(10))).Should().BeTrue("the loop waits for its next renewal");
        var before = _turns.Renewals;
        _db.Advance(Interval);
        _time.Advance(Interval);
        (await _turns.WaitForRenewalAsync(before, TimeSpan.FromSeconds(10))).Should().BeTrue("the renewal ran");
    }

    private void RegisterBeforeTheInstall(string version)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(Type);
        _registry.TryRegister(factory, PluginFactoryOrigin.HotNativeInstall, version).Should().BeTrue();
    }

    private PluginRuntimeRecords NewRecords()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(Me);
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));
        _registry = new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        return new PluginRuntimeRecords(
            _registry,
            new NativeBootLedger(), new SafeModeState(false, null), identity, membership, clock, _lifetime);
    }

    private PluginInstallBroadcaster Build(
        PluginRuntimeRecords records, IServiceScopeFactory? scopeFactory = null, IPluginInstallActivator? activator = null)
    {
        activator ??= _activator;
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(Me);
        PluginRollTurnRunner? runner = null;
        var broadcaster = new PluginInstallBroadcaster(
            replicaIdentity: identity,
            lockProvider: _locks,
            activator: activator,
            logger: NullLogger<PluginInstallBroadcaster>.Instance,
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            clusterBus: new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus(),
            scopeFactory: scopeFactory,
            runtimeRecords: records,
            turnRunner: new Lazy<PluginRollTurnRunner>(() => runner!),
            installGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight());
        runner = new PluginRollTurnRunner(
            identity, records, broadcaster, activator, _state, _turns, Pruner, _inFlight,
            Options.Create(new PluginRollOptions { TurnLeaseSeconds = 30, TurnBudgetSeconds = 300 }),
            new PluginRollMonotonicClock(_time), _runnerLog);
        return broadcaster;
    }

    private static IServiceScopeFactory ScopeFactoryWithInstallation(string pluginTypeId, string version)
    {
        var records = new Reeve.Tests.Shared.Fakes.FakePluginInstallationRecords();
        records.Add(pluginTypeId, version);
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(IPluginInstallationRecords)).Returns(records);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);
        return scopeFactory;
    }

    private sealed class RecordingTurns(InMemoryPluginRollTurns inner, Action<string> note) : IPluginRollTurns
    {
        private readonly SemaphoreSlim _renewed = new(0);
        private readonly TaskCompletionSource _renewStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _renewals;
        private int _releaseCalls;

        public Exception? ClaimFault { get; set; }

        public int ReleaseFailures { get; set; }

        public int Renewals => Volatile.Read(ref _renewals);

        public int ReleaseCalls => Volatile.Read(ref _releaseCalls);

        public RenewResult? LastRenewal { get; private set; }

        public bool RenewHangsThenThrows { get; set; }

        public async Task<bool> WaitForRenewalStartAsync(TimeSpan timeout)
        {
            try
            {
                await _renewStarted.Task.WaitAsync(timeout);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        public async Task<bool> WaitForRenewalAsync(int after, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (Renewals <= after)
            {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !await _renewed.WaitAsync(left))
                {
                    return false;
                }
            }

            return true;
        }

        public Task<PluginRollRow?> ReadAsync(string pluginTypeId, CancellationToken ct) => inner.ReadAsync(pluginTypeId, ct);

        public Task<bool> AdoptAsync(string pluginTypeId, Guid intentId, string targetVersion, Guid? checkedOwner, CancellationToken ct) =>
            inner.AdoptAsync(pluginTypeId, intentId, targetVersion, checkedOwner, ct);

        public Task<bool> ClaimAsync(
            string pluginTypeId, Guid intentId, string targetVersion, string replicaId, Guid turnId, CancellationToken ct)
        {
            note("claim");
            return ClaimFault is { } fault
                ? Task.FromException<bool>(fault)
                : inner.ClaimAsync(pluginTypeId, intentId, targetVersion, replicaId, turnId, ct);
        }

        public async Task<RenewResult> RenewAsync(string pluginTypeId, Guid intentId, Guid turnId, CancellationToken ct)
        {
            if (RenewHangsThenThrows)
            {
                _renewStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => { }, TaskScheduler.Default);
                throw new InvalidOperationException("the connection broke as the renewal was cancelled");
            }

            var result = await inner.RenewAsync(pluginTypeId, intentId, turnId, ct);
            LastRenewal = result;
            Interlocked.Increment(ref _renewals);
            _renewed.Release();
            return result;
        }

        public async Task<bool> ReleaseAsync(
            string pluginTypeId, Guid intentId, Guid turnId, string replicaId,
            TurnOutcome outcome, string reason, Guid newHaltId, CancellationToken ct)
        {
            Interlocked.Increment(ref _releaseCalls);
            if (ReleaseFailures > 0)
            {
                ReleaseFailures--;
                throw new InvalidOperationException("the release did not reach the database");
            }

            note($"release:{TurnOutcomeFunction.Wire(outcome)}");
            return await inner.ReleaseAsync(pluginTypeId, intentId, turnId, replicaId, outcome, reason, newHaltId, ct);
        }

        public Task<Guid?> RecordFaultsAsync(
            string pluginTypeId, Guid intentId, Guid? readHaltId, IReadOnlyDictionary<string, RollFaultEntry> faults,
            Guid haltId, string reason, string replicaId, CancellationToken ct) =>
            inner.RecordFaultsAsync(pluginTypeId, intentId, readHaltId, faults, haltId, reason, replicaId, ct);

        public Task<bool> RetryAsync(string pluginTypeId, Guid intentId, Guid shownHaltId, string actor, CancellationToken ct) =>
            inner.RetryAsync(pluginTypeId, intentId, shownHaltId, actor, ct);

        public Task<bool> GiveUpAsync(string pluginTypeId, Guid intentId, string actor, CancellationToken ct) =>
            inner.GiveUpAsync(pluginTypeId, intentId, actor, ct);
    }

    private sealed class CountingTimeProvider : TimeProvider
    {
        private readonly FakeTimeProvider _inner = new();
        private readonly SemaphoreSlim _created = new(0);

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

        public override long GetTimestamp() => _inner.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _inner.CreateTimer(callback, state, dueTime, period);
            _created.Release();
            return timer;
        }

        public Task<bool> WaitForTimerAsync(TimeSpan timeout) => _created.WaitAsync(timeout);

        public void Advance(TimeSpan by) => _inner.Advance(by);
    }

    private sealed class KeyedLocks : IClusterMutexProvider
    {
        private readonly HashSet<string> _held = new(StringComparer.Ordinal);

        public List<string> Requested { get; } = [];

        public Action? OnAcquire { get; set; }

        public void Hold(string key)
        {
            lock (_held)
            {
                _held.Add(key);
            }
        }

        public Task<IClusterMutex?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default)
        {
            IClusterMutex? taken;
            lock (_held)
            {
                Requested.Add(lockKey);
                taken = _held.Add(lockKey) ? new Held(this, lockKey) : null;
            }

            if (taken is not null)
            {
                OnAcquire?.Invoke();
            }

            return Task.FromResult(taken);
        }

        private void Release(string key)
        {
            lock (_held)
            {
                _held.Remove(key);
            }
        }

        private sealed class Held(KeyedLocks owner, string key) : IClusterMutex
        {
            public string Key => key;

            public string Token => "keyed";

            public CancellationToken Lost => CancellationToken.None;

            public TimeSpan RemainingValidity { get; set; } = TimeSpan.FromSeconds(27);

            public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

            public ValueTask DisposeAsync()
            {
                owner.Release(key);
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class StubLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => Stop();

        public void Stop() => _stopping.Cancel();

        public void Dispose() => _stopping.Dispose();
    }
}
