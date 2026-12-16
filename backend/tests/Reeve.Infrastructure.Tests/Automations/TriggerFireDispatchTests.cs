using Reeve.Cluster;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Application.Bootstrap;
using Reeve.Application.Telemetry;
using Reeve.Application.Workflows;
using Reeve.Domain.Entities;
using System.Text.Json;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Placement;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerFireDispatchTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    private const int RunSlots = 4;

    private readonly InfrastructureDeviceStateFeed _feed = new(NullLogger<InfrastructureDeviceStateFeed>.Instance);
    private readonly IWorkflowEngine _engine = Substitute.For<IWorkflowEngine>();
    private readonly IWorkflowFireDedup _fireDedup = Substitute.For<IWorkflowFireDedup>();
    private readonly ReplicaEligibility _eligibility = new();
    private readonly TestTriggerSync.SettablePhase _phase = TestTriggerSync.Serving();
    private IServiceScopeFactory _scopeFactory = null!;
    private DbContextOptions<ReeveDbContext> _dbOptions = null!;
    private Reeve.Infrastructure.Automations.Seams.ReeveWorkflowWakeSource _wakeSource = null!;
    private readonly List<string> _calls = [];
    private readonly TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Guid _deviceId = Guid.NewGuid();
    private readonly Guid _workflowId = Guid.NewGuid();
    private ReeveDbContext _db = null!;
    private TriggerRunDispatcher _dispatcher = null!;
    private TriggerSyncRunner _runner = null!;
    private Guid _triggerId;
    private TriggerContext? _captured;
    private IDisposable _waiters = null!;
    private readonly RecordingLogger<TriggerSyncRunner> _runnerLog = new();
    private readonly HidingOwnerDeviceView _owners = new();
    private readonly SwitchablePlacement _placement = new();
    private readonly ScriptedOwnerRouter _poolHost = new();

    public async ValueTask InitializeAsync()
    {
        var dbOptions = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"trigger-fire-dispatch-{Guid.NewGuid():N}")
            .Options;
        _db = new ReeveDbContext(dbOptions);
        _db.LogicalDevices.Add(new LogicalDevice(
            _deviceId, "Switch", "Hall switch", null,
            new DeviceSource(Guid.NewGuid(), "hall-switch", "Switch", null, DateTimeOffset.UtcNow), DateTimeOffset.UtcNow));
        var automation = new Automation(
            Guid.NewGuid(), "Hall light on", null, _workflowId, null,
            isEnabled: true, isDebugMode: false, createdByUserId: Guid.NewGuid(), createdAtUtc: DateTimeOffset.UtcNow);
        _db.Automations.Add(automation);
        _triggerId = Guid.NewGuid();
        _db.AutomationTriggers.Add(new AutomationTrigger(
            _triggerId, automation.Id, "StateChange",
            $$"""{"deviceId":"{{_deviceId}}","canonicalCapabilityKey":"light.isOn","toValue":"true"}""",
            isEnabled: true, createdAtUtc: DateTimeOffset.UtcNow));
        _db.AutomationTriggers.Add(new AutomationTrigger(
            Guid.NewGuid(), automation.Id, "DeviceEvent", "{}", isEnabled: true, createdAtUtc: DateTimeOffset.UtcNow));
        await _db.SaveChangesAsync();

        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(ReeveDbContext)).Returns(_db);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        _engine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call => AdmitThenSleepAsync(call.ArgAt<CancellationToken>(6)));
        _fireDedup.TryClaimFireAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(true);
        var wakeSource = TestWakeSource.Over(new WorkflowParkedWait(
            Guid.NewGuid(), Guid.NewGuid(), WorkflowSuspensionKind.WaitForTrigger,
            new HashSet<string>(StringComparer.Ordinal)
                { WorkflowDependencyKeys.TriggerIdPrefix + _triggerId },
            DateTimeOffset.UtcNow));
        _waiters = wakeSource.Subscribe((_, _) =>
        {
            Record("waiters");
            return Task.CompletedTask;
        });

        _dispatcher = new TriggerRunDispatcher(
            Options.Create(new TriggerRunOptions { MaxConcurrent = RunSlots, QueueCapacity = 16 }),
            new DomainMetrics(new PrivateMeterFactory()),
            NullLogger<TriggerRunDispatcher>.Instance);
        await _dispatcher.StartAsync(CancellationToken.None);

        _scopeFactory = scopeFactory;
        _dbOptions = dbOptions;
        _wakeSource = wakeSource;
        _runner = Runner(_engine, _dispatcher, _eligibility, _phase, CapturingFactory());

        await _runner.RunCycleAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        _waiters.Dispose();
        await _runner.StopFeedDrivenTriggersAsync();
        await _dispatcher.StopAsync(CancellationToken.None);
        _dispatcher.Dispose();
        await _db.DisposeAsync();
    }

    [Fact]
    public async Task A_sleeping_run_does_not_hold_up_the_feed_or_the_next_fire()
    {
        await PublishAsync(isOn: false).WaitAsync(Patience);
        await PublishAsync(isOn: true).WaitAsync(Patience);
        await WaitForRunsAsync(1);

        await PublishAsync(isOn: false).WaitAsync(Patience);
        await PublishAsync(isOn: true).WaitAsync(Patience);

        await WaitForRunsAsync(2);
    }

    [Fact]
    public async Task A_fire_on_a_device_the_workflow_owner_may_not_view_reaches_neither_a_run_nor_a_waiter_and_is_logged_once()
    {
        _owners.Hide(_workflowId, _deviceId);

        for (var fire = 0; fire < 2; fire++)
        {
            await PublishAsync(isOn: false).WaitAsync(Patience);
            await PublishAsync(isOn: true).WaitAsync(Patience);
        }
        await _dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);

        Calls().Should().BeEmpty("the owner may not see the device, so its fire neither runs nor wakes a parked run");
        _runnerLog.At(LogLevel.Information).Count(line => line.Contains(_deviceId.ToString(), StringComparison.Ordinal))
            .Should().Be(1, "two dropped fires of one automation on one device are said once");

        _owners.Show(_workflowId, _deviceId);
        await PublishAsync(isOn: false).WaitAsync(Patience);
        await PublishAsync(isOn: true).WaitAsync(Patience);

        await WaitForRunsAsync(1);
        Calls().Should().Contain("waiters", "a device the owner may view fires as before");
    }

    [Fact]
    public async Task A_fire_whose_owner_lookup_failed_is_dropped_without_counting_the_device_as_hidden()
    {
        _owners.FailLookup(_workflowId, _deviceId);

        await PublishAsync(isOn: false).WaitAsync(Patience);
        await PublishAsync(isOn: true).WaitAsync(Patience);
        await _dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);

        Calls().Should().BeEmpty("a fire whose owner's access could not be read is dropped");
        _runnerLog.At(LogLevel.Information).Should().NotContain(line => line.Contains(_deviceId.ToString(), StringComparison.Ordinal),
            "a failed lookup is not a refusal, so it is not said as one");

        _owners.Show(_workflowId, _deviceId);
        _owners.Hide(_workflowId, _deviceId);
        await PublishAsync(isOn: false).WaitAsync(Patience);
        await PublishAsync(isOn: true).WaitAsync(Patience);
        await _dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);

        _runnerLog.At(LogLevel.Information).Count(line => line.Contains(_deviceId.ToString(), StringComparison.Ordinal))
            .Should().Be(1, "the failed lookup did not mark the device hidden, so the first real refusal is said");

        _owners.Show(_workflowId, _deviceId);
        await PublishAsync(isOn: false).WaitAsync(Patience);
        await PublishAsync(isOn: true).WaitAsync(Patience);

        await WaitForRunsAsync(1);
        Calls().Should().Contain("waiters", "once the lookup answers, a device the owner may view fires");
    }

    [Fact]
    public async Task A_fire_whose_run_the_pool_host_started_does_not_run_here_and_lets_the_next_fire_through()
    {
        _placement.At = new WorkflowRunPlacement.PoolHost(["pool-b"]);
        _poolHost.Answer = new OwnerAnswer.Ran(JsonSerializer.Serialize(ForwardedStartAnswer.DecidedAs("Admitted"), FireStartJson.Default.ForwardedStartAnswer));

        await PublishAsync(isOn: false).WaitAsync(Patience);
        await PublishAsync(isOn: true).WaitAsync(Patience);
        await PublishAsync(isOn: false).WaitAsync(Patience);
        await PublishAsync(isOn: true).WaitAsync(Patience);
        await Spin.UntilAsync(() => _poolHost.Asked.Count >= 2, Patience);
        await _dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);

        var sent = JsonSerializer.Deserialize(_poolHost.Asked.First(), FireStartJson.Default.ForwardedFireStart)!;
        sent.WorkflowId.Should().Be(_workflowId);
        sent.TriggerId.Should().Be(_triggerId);
        sent.Pools.Should().Equal(["pool-b"]);
        await _engine.DidNotReceiveWithAnyArgs().ExecuteAsync(default, default, default, default, default, default, default);
    }

    [Fact]
    public async Task A_fire_the_pool_host_did_not_take_runs_here()
    {
        _placement.At = new WorkflowRunPlacement.PoolHost(["pool-b"]);
        _poolHost.Answer = new OwnerAnswer.NotRun(OwnerNotRunReason.NotTaken);

        await PublishAsync(isOn: false).WaitAsync(Patience);
        await PublishAsync(isOn: true).WaitAsync(Patience);

        await WaitForRunsAsync(1);
        _poolHost.Asked.Should().ContainSingle();
    }

    [Fact]
    public async Task A_fire_the_pool_host_took_without_confirming_is_not_run_here()
    {
        _placement.At = new WorkflowRunPlacement.PoolHost(["pool-b"]);
        _poolHost.Answer = new OwnerAnswer.Unconfirmed(OwnerUnconfirmedReason.NoAnswer);

        await PublishAsync(isOn: false).WaitAsync(Patience);
        await PublishAsync(isOn: true).WaitAsync(Patience);
        await Spin.UntilAsync(() => _poolHost.Asked.Count >= 1, Patience);
        await _dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);

        await _engine.DidNotReceiveWithAnyArgs().ExecuteAsync(default, default, default, default, default, default, default);
    }

    [Fact]
    public async Task A_start_forwarded_from_another_replica_runs_on_this_replicas_run_lane_and_reports_its_admission_first()
    {
        var decisions = new System.Collections.Concurrent.ConcurrentQueue<WorkflowAdmissionDecisionKind?>();
        var start = new FireRunStart(Guid.NewGuid(), _triggerId, _workflowId, new Dictionary<string, object?> { ["level"] = 3L }, null, false, null);

        ((IForwardedFireRuns)_runner).TryEnqueue(start, decision => decisions.Enqueue(decision?.Kind)).Should().BeTrue();

        await WaitForRunsAsync(1);
        decisions.First().Should().Be(WorkflowAdmissionDecisionKind.Admitted);
        await _engine.Received(1).ExecuteAsync(
            _workflowId,
            Arg.Is<WorkflowFire?>(fire => fire!.TriggerId == _triggerId && Equals(fire.Payload["level"], 3L)),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_forwarded_start_that_fails_before_admission_still_answers_the_sender_and_is_logged()
    {
        _engine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyDictionary<string, object?>>>(_ => throw new InvalidOperationException("the engine broke"));
        var answered = new TaskCompletionSource<WorkflowAdmissionDecision?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = new FireRunStart(Guid.NewGuid(), _triggerId, _workflowId, null, null, false, null);

        ((IForwardedFireRuns)_runner).TryEnqueue(start, decision => answered.TrySetResult(decision)).Should().BeTrue();

        (await answered.Task.WaitAsync(Patience)).Should().BeNull("the run ended without an admission decision, and the sender must not wait out its budget");
        await _dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
        _runnerLog.At(LogLevel.Error).Should().ContainSingle().Which.Should().Contain(_workflowId.ToString());
    }

    [Fact]
    public async Task Fenced_replica_does_not_claim_a_feed_driven_fire()
    {
        _eligibility.Fence();

        await PublishAsync(isOn: false);
        await PublishAsync(isOn: true);
        _wake.TrySetResult();
        await _dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);

        await _fireDedup.DidNotReceive().TryClaimFireAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await _engine.DidNotReceiveWithAnyArgs().ExecuteAsync(default, default, default, default, default, default, default);
    }

    [Fact]
    public async Task Draining_replica_does_not_claim_a_feed_driven_fire()
    {
        _phase.Current = ReplicaPhase.Draining;

        await PublishObservedAsync(isOn: false);
        await PublishObservedAsync(isOn: true);
        _wake.TrySetResult();
        await _dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);

        await _fireDedup.DidNotReceive().TryClaimFireAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await _engine.DidNotReceiveWithAnyArgs().ExecuteAsync(default, default, default, default, default, default, default);
    }

    [Fact]
    public async Task A_fire_both_replicas_see_is_run_once_by_the_serving_peer_and_not_lost_to_the_draining_one()
    {
        var claimed = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var peerWonClaims = 0;
        var drainingAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fireDedup.TryClaimFireAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                drainingAsked.TrySetResult();
                return claimed.TryAdd(call.ArgAt<string>(0), true);
            });
        var peerDedup = Substitute.For<IWorkflowFireDedup>();
        peerDedup.TryClaimFireAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.WhenAny(drainingAsked.Task, Spin.UntilAsync(() => _dispatcher.FinishedItems >= 1, Patience));
                var won = claimed.TryAdd(call.ArgAt<string>(0), true);
                if (won)
                    Interlocked.Increment(ref peerWonClaims);
                return won;
            });
        var peerEngine = Substitute.For<IWorkflowEngine>();
        var peerRuns = 0;
        peerEngine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                WorkflowRunObservationScope.Consume()?.OnAdmissionDecided?.Invoke(
                    new WorkflowAdmissionDecision(_workflowId, WorkflowAdmissionDecisionKind.Admitted));
                Interlocked.Increment(ref peerRuns);
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
            });
        var peerDispatcher = NewDispatcher();
        await peerDispatcher.StartAsync(CancellationToken.None);
        var peer = Runner(peerEngine, peerDispatcher, new ReplicaEligibility(), TestTriggerSync.Serving(), capturing: null, dedup: peerDedup);
        await peer.RunCycleAsync(CancellationToken.None);
        try
        {
            _phase.Current = ReplicaPhase.Draining;

            await PublishObservedAsync(isOn: false);
            await PublishObservedAsync(isOn: true);
            await _dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
            await peerDispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);

            peerWonClaims.Should().Be(1, "the draining replica left the key alone, so the peer's claim is won");
            peerRuns.Should().Be(1, "the serving peer claims the fire the draining replica left alone, and runs it");
            await _engine.DidNotReceiveWithAnyArgs().ExecuteAsync(default, default, default, default, default, default, default);
        }
        finally
        {
            await peer.StopFeedDrivenTriggersAsync();
            await peerDispatcher.StopAsync(CancellationToken.None);
            peerDispatcher.Dispose();
        }
    }

    [Fact]
    public async Task The_claimed_key_keeps_the_payload_marker_in_front_of_the_arm_identity()
    {
        await _feed.PublishAsync(Snapshot(isOn: false) with { StateJson = """{"state":"OFF"}""" }, CancellationToken.None);
        await _feed.PublishAsync(Snapshot(isOn: true) with { StateJson = """{"state":"ON"}""" }, CancellationToken.None);
        await WaitForRunsAsync(1);
        await PublishObservedAsync(isOn: false);
        await PublishObservedAsync(isOn: true);
        await WaitForRunsAsync(2);

        var keys = _fireDedup.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IWorkflowFireDedup.TryClaimFireAsync))
            .Select(call => (string)call.GetArguments()[0]!)
            .ToList();
        keys.Should().HaveCount(2);
        keys.Should().NotBeEmpty().And.OnlyContain(key => key.Contains($"trigger:{_triggerId:N}|") && key.Contains("|arm:"));
        FireDedupKey.IsPayloadNamed(keys[0]).Should().BeTrue("the untimed edge names only its payload");
        FireDedupKey.IsPayloadNamed(keys[1]).Should().BeFalse("the observed edge names its occurrence");
    }

    [Fact]
    public async Task Waiters_hear_about_a_fire_before_its_own_run_starts()
    {
        await PublishAsync(isOn: false);
        await PublishAsync(isOn: true);
        await WaitForRunsAsync(1);

        Calls().Should().Equal(["waiters", "run"],
            "a run that suspends on its own trigger must not be resumed by the fire that started it");
    }

    [Fact]
    public async Task A_waiter_hears_a_fire_while_every_run_slot_is_held_by_a_sleeping_run()
    {
        await PublishAsync(isOn: false);
        for (var run = 1; run <= RunSlots; run++)
        {
            await PublishAsync(isOn: true);
            await WaitForAsync("run", run);
            await PublishAsync(isOn: false);
        }

        await PublishAsync(isOn: true);

        await WaitForAsync("waiters", RunSlots + 1);
    }

    [Fact]
    public async Task A_queued_run_of_an_automation_disabled_meanwhile_does_not_run()
    {
        await PublishAsync(isOn: false);
        for (var run = 1; run <= RunSlots; run++)
        {
            await PublishAsync(isOn: true);
            await WaitForAsync("run", run);
            await PublishAsync(isOn: false);
        }

        await PublishAsync(isOn: true);
        await WaitForAsync("waiters", RunSlots + 1);

        var automation = await _db.Automations.SingleAsync();
        automation.SetEnabled(false, DateTimeOffset.UtcNow);
        await _db.SaveChangesAsync();

        _wake.TrySetResult();
        await _dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);

        Calls().Count(call => call == "run").Should().Be(RunSlots, "the queued run belongs to a disabled automation");
    }

    [Fact]
    public async Task A_fire_whose_caller_is_already_cancelled_starts_nothing()
    {
        _captured.Should().NotBeNull("the runner must have armed the capturing trigger");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await _captured!.FireAsync(null, null, cancelled.Token).WaitAsync(Patience);
        await _dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);

        Calls().Should().BeEmpty("a trigger that is being stopped does not start a run");
    }

    [Fact]
    public async Task A_start_refused_for_one_verdict_on_every_fire_is_logged_once_at_warning_and_never_at_error()
    {
        var refusal = DoesNotCompile(_workflowId, versionId: Guid.NewGuid(), "block-type-unknown");
        RefuseEveryStartWith(() => refusal);

        await FireAndSettleAsync(times: 3);

        _runnerLog.At(LogLevel.Error).Should().BeEmpty("a refusal is a verdict about the version, not a fault of this fire");
        RefusalWarnings().Should().ContainSingle("the same verdict three times is said once")
            .Which.Should().Contain("does not compile").And.Contain("block-type-unknown");
    }

    [Fact]
    public async Task A_new_verdict_is_logged_again_and_so_is_the_same_one_after_an_admitted_start()
    {
        var versionId = Guid.NewGuid();
        var first = DoesNotCompile(_workflowId, versionId, "block-type-unknown");
        var second = DoesNotCompile(_workflowId, versionId, "port-type-mismatch");
        var next = first;
        RefuseEveryStartWith(() => next);

        await FireAndSettleAsync(times: 2);
        next = second;
        await FireAndSettleAsync(times: 2);
        AdmitEveryStart();
        await FireAndSettleAsync(times: 1);
        RefuseEveryStartWith(() => second);
        await FireAndSettleAsync(times: 2);

        RefusalWarnings().Should().HaveCount(3,
            "each change of verdict is said once, and an admitted start makes the next refusal news again");
        _runnerLog.At(LogLevel.Error).Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_whose_compilation_could_not_be_answered_is_logged_once_per_fault_at_warning()
    {
        var versionId = Guid.NewGuid();
        RefuseEveryStartWith(() => new WorkflowCompilationUnansweredException(
            _workflowId, versionId, new TimeoutException("the verdict store did not answer")));

        await FireAndSettleAsync(times: 3);

        _runnerLog.At(LogLevel.Error).Should().BeEmpty();
        RefusalWarnings().Should().ContainSingle()
            .Which.Should().Contain("could not be answered").And.Contain(nameof(TimeoutException));
    }

    private IReadOnlyList<string> RefusalWarnings() =>
        [.. _runnerLog.At(LogLevel.Warning).Where(line => line.Contains(_workflowId.ToString()))];

    private static WorkflowDoesNotCompileException DoesNotCompile(Guid workflowId, Guid versionId, string ruleId) =>
        new([new CompilationDiagnostic(ruleId, $"{ruleId} at n1", NodeId: "n1")], workflowId, versionId);

    private void RefuseEveryStartWith(Func<Exception> refusal) =>
        _engine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyDictionary<string, object?>>>(_ =>
            {
                var thrown = refusal();
                WorkflowRunObservationScope.Consume()?.OnAdmissionDecided?.Invoke(
                    new WorkflowAdmissionDecision(_workflowId, WorkflowAdmissionDecisionKind.Failed) { Exception = thrown });
                Record("refused");
                return Task.FromException<IReadOnlyDictionary<string, object?>>(thrown);
            });

    private void AdmitEveryStart() =>
        _engine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                WorkflowRunObservationScope.Consume()?.OnAdmissionDecided?.Invoke(
                    new WorkflowAdmissionDecision(_workflowId, WorkflowAdmissionDecisionKind.Admitted));
                Record("run");
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
            });

    private async Task FireAndSettleAsync(int times)
    {
        _captured.Should().NotBeNull("the runner must have armed the capturing trigger");
        for (var fire = 0; fire < times; fire++)
        {
            await _captured!.FireAsync(null, null, CancellationToken.None).WaitAsync(Patience);
            await _dispatcher.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Text)> _lines = [];

        public IReadOnlyList<string> At(LogLevel level)
        {
            lock (_lines) return [.. _lines.Where(line => line.Level == level).Select(line => line.Text)];
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add((logLevel, formatter(state, exception)));
        }
    }

    private sealed class SwitchablePlacement : IWorkflowRunPlacement
    {
        public WorkflowRunPlacement At { get; set; } = WorkflowRunPlacement.Here;

        public Task<WorkflowRunPlacement> ForWorkflowAsync(Guid workflowId, CancellationToken cancellationToken) => Task.FromResult(At);

        public bool HostsAll(IReadOnlyList<string> pools) => false;
    }

    private sealed class ScriptedOwnerRouter : IOwnerRouter
    {
        public OwnerAnswer Answer { get; set; } = new OwnerAnswer.NotRun(OwnerNotRunReason.NoOwner);

        public System.Collections.Concurrent.ConcurrentQueue<string> Asked { get; } = new();

        public TimeSpan SendOverhead => TimeSpan.Zero;

        public Task<OwnerAnswer> AskOwnerAsync(OwnerKey key, string kind, string payload, OwnerBudget budget, CancellationToken cancellationToken)
        {
            Asked.Enqueue(payload);
            return Task.FromResult(Answer);
        }
    }

    private TriggerSyncRunner Runner(
        IWorkflowEngine engine, TriggerRunDispatcher dispatcher, ReplicaEligibility eligibility, IReplicaPhase phase,
        ITriggerPluginFactory? capturing, IWorkflowFireDedup? dedup = null) =>
        new(
            _scopeFactory,
            new TriggerPluginRegistry(
                capturing is null ? [new StateChangeTriggerPluginFactory(_feed)] : [new StateChangeTriggerPluginFactory(_feed), capturing], []),
            engine,
            TestTriggerSync.Reloader(),
            new SafeModeState(false, null),
            _runnerLog,
            dispatcher,
            _wakeSource,
            matchGate: new AutomationTriggerMatchGate(
                GateScopes(_dbOptions),
                new TriggerStateConditionRegistry([]),
                Reeve.Tests.Shared.TestTriggerSync.NoRemovedDevices, _owners, NullLogger<AutomationTriggerMatchGate>.Instance),
            fireDedup: dedup ?? _fireDedup,
            workflowOptions: Options.Create(new WorkflowOptions()), TimeProvider.System, eligibility,
            Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(_scopeFactory), phase, TestTriggerSync.Lanes(),
            new FireStartForwarding(_placement, _poolHost, NullLogger<FireStartForwarding>.Instance));

    private static TriggerRunDispatcher NewDispatcher() =>
        new(Options.Create(new TriggerRunOptions { MaxConcurrent = RunSlots, QueueCapacity = 16 }),
            new DomainMetrics(new PrivateMeterFactory()),
            NullLogger<TriggerRunDispatcher>.Instance);

    private static IServiceScopeFactory GateScopes(DbContextOptions<ReeveDbContext> options)
    {
        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(_ =>
        {
            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(ReeveDbContext)).Returns(new ReeveDbContext(options));
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            return scope;
        });
        return factory;
    }

    private ITriggerPluginFactory CapturingFactory()
    {
        var plugin = Substitute.For<ITriggerPlugin>();
        plugin.StartAsync(Arg.Any<TriggerContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _captured = call.Arg<TriggerContext>();
                return Task.CompletedTask;
            });
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("DeviceEvent");
        factory.Create(Arg.Any<IReadOnlyDictionary<string, string>>()).Returns(plugin);
        return factory;
    }

    private Task PublishAsync(bool isOn) => _feed.PublishAsync(Snapshot(isOn), CancellationToken.None);

    private Task PublishObservedAsync(bool isOn) =>
        _feed.PublishAsync(Snapshot(isOn) with { SourceTimestampUtc = DateTimeOffset.UtcNow }, CancellationToken.None);

    private DeviceStateSnapshot Snapshot(bool isOn) =>
        new(_deviceId, $"ext-{_deviceId:N}", null, DateTimeOffset.UtcNow)
        {
            CanonicalState = new Dictionary<string, string?> { ["light.isOn"] = isOn ? "true" : "false" },
        };

    private Task<IReadOnlyDictionary<string, object?>> AdmitThenSleepAsync(CancellationToken cancellationToken)
    {
        WorkflowRunObservationScope.Consume()?.OnAdmissionDecided?.Invoke(
            new WorkflowAdmissionDecision(_workflowId, WorkflowAdmissionDecisionKind.Admitted));
        return SleepUntilCancelledAsync(cancellationToken);
    }

    private async Task<IReadOnlyDictionary<string, object?>> SleepUntilCancelledAsync(CancellationToken cancellationToken)
    {
        Record("run");
        await _wake.Task.WaitAsync(cancellationToken);
        return new Dictionary<string, object?>();
    }

    private Task WaitForRunsAsync(int expected) => WaitForAsync("run", expected);

    private async Task WaitForAsync(string call, int expected)
    {
        await Spin.UntilAsync(() => Calls().Count(recorded => recorded == call) >= expected, Patience);
    }

    private void Record(string call)
    {
        lock (_calls) _calls.Add(call);
    }

    private List<string> Calls()
    {
        lock (_calls) return [.. _calls];
    }

    private sealed class PrivateMeterFactory : System.Diagnostics.Metrics.IMeterFactory
    {
        public System.Diagnostics.Metrics.Meter Create(System.Diagnostics.Metrics.MeterOptions options) =>
            new(options.Name, options.Version);

        public void Dispose()
        {
        }
    }
}
