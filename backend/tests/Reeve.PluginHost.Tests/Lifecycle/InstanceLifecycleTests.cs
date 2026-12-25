using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Lifecycle;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.PluginHost.Tests.Lifecycle;

public sealed class InstanceLifecycleTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
    private static readonly InstanceBuild V1 = new("fixture.plugin", "sha", null, 1);
    private static readonly InstanceBuild V2 = new("fixture.plugin", "sha", null, 2);
    private static readonly byte[] Drained = [1, 2, 3];

    private readonly Guid id = Guid.NewGuid();
    private readonly FakeRuntime runtime = new();
    private readonly FakeSpecs specs = new();
    private readonly FakeDrain drain = new();
    private readonly FakeTimeProvider clock = new();

    private InstanceLifecycle Lifecycle() => new(id, runtime, specs, drain, clock, NullLogger.Instance);

    [Fact]
    public async Task A_start_pulls_the_spec_creates_starts_and_answers_running_with_the_facts()
    {
        var state = await Lifecycle().StartAsync(V1);

        var running = state.Should().BeOfType<InstanceState.Running>().Subject;
        running.LoadedBuild.Should().Be(V1);
        running.Contracts.Should().Contain("drain");
        runtime.Log.Should().Equal("create", "start");
        specs.Pulls.Should().Be(1);
    }

    [Fact]
    public async Task A_start_of_a_running_instance_answers_running_without_creating_it_again()
    {
        var lifecycle = Lifecycle();
        await lifecycle.StartAsync(V1);

        var state = await lifecycle.StartAsync(V2);

        state.Should().BeOfType<InstanceState.Running>().Which.LoadedBuild.Should().Be(V1);
        runtime.Log.Should().Equal("create", "start");
        specs.Pulls.Should().Be(1);
    }

    [Fact]
    public async Task An_instance_that_ends_by_itself_is_reported_with_its_incarnation_and_started_anew_by_the_next_start()
    {
        var reported = new TaskCompletionSource<(long Incarnation, Fault Fault)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifecycle = new InstanceLifecycle(id, runtime, specs, drain, clock, NullLogger.Instance, (incarnation, fault) =>
        {
            reported.SetResult((incarnation, fault));
            return Task.CompletedTask;
        });
        var running = (InstanceState.Running)await lifecycle.StartAsync(V1);
        var crash = new Fault(InstanceFaults.ProcessEnded, "It crashed.", new Dictionary<string, string>());

        runtime.End.SetResult(crash);

        (await reported.Task.WaitAsync(Guard)).Should().Be((running.Incarnation, crash));
        lifecycle.IsRunning.Should().BeFalse();
        (await lifecycle.StartAsync(V1)).Should().BeOfType<InstanceState.Running>().Which.Incarnation.Should().NotBe(running.Incarnation);
        runtime.Log.Should().Equal("create", "start", "create", "start");
    }

    [Fact]
    public async Task The_end_of_a_former_incarnation_is_not_reported()
    {
        var reported = new List<long>();
        var lifecycle = new InstanceLifecycle(id, runtime, specs, drain, clock, NullLogger.Instance, (incarnation, _) =>
        {
            reported.Add(incarnation);
            return Task.CompletedTask;
        });
        await lifecycle.StartAsync(V1);
        var former = runtime.End;
        await lifecycle.ReloadAsync(V1);

        former.SetResult(new Fault(InstanceFaults.ProcessEnded, "It crashed.", new Dictionary<string, string>()));
        await former.Task;
        await lifecycle.HealthAsync();

        reported.Should().BeEmpty();
        lifecycle.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task A_stop_requested_during_a_start_waits_for_it_and_then_stops_the_instance()
    {
        var lifecycle = Lifecycle();
        runtime.Hold("create");

        var start = lifecycle.StartAsync(V1);
        await runtime.Reached("create");
        var stop = lifecycle.StopAsync();
        stop.IsCompleted.Should().BeFalse();
        runtime.Log.Should().Equal("create");
        runtime.Let("create");

        (await start.WaitAsync(Guard)).Should().BeOfType<InstanceState.Running>();
        (await stop.WaitAsync(Guard)).Should().BeOfType<InstanceState.Stopped>();
        runtime.Log.Should().Equal("create", "start", "capture", "dispose");
    }

    [Fact]
    public async Task A_reload_captures_disposes_creates_starts_and_restores_in_that_order()
    {
        var lifecycle = Lifecycle();
        runtime.Captured = Drained;
        await lifecycle.StartAsync(V1);

        var state = await lifecycle.ReloadAsync(V2);

        state.Should().BeOfType<InstanceState.Running>().Which.LoadedBuild.Should().Be(V2);
        runtime.Log.Should().Equal("create", "start", "capture", "dispose", "create", "start", "restore");
        runtime.Restored.Should().Equal(Drained);
        specs.Pulls.Should().Be(2);
        drain.Kept.Should().BeEmpty();
    }

    [Fact]
    public async Task A_reload_whose_start_fails_keeps_the_captured_drain_for_the_next_start()
    {
        var lifecycle = Lifecycle();
        runtime.Captured = Drained;
        await lifecycle.StartAsync(V1);
        runtime.FailOn("create");

        var failed = await lifecycle.ReloadAsync(V2);
        runtime.FailOn(null);
        var recovered = await lifecycle.StartAsync(V2);

        failed.Should().BeOfType<InstanceState.Failed>();
        recovered.Should().BeOfType<InstanceState.Running>();
        drain.Kept.Should().Equal(Drained);
        runtime.Restored.Should().Equal(Drained);
        drain.Held.Should().BeNull();
    }

    [Fact]
    public async Task A_stop_keeps_the_captured_drain_and_the_next_start_restores_and_consumes_it()
    {
        var lifecycle = Lifecycle();
        runtime.Captured = Drained;
        await lifecycle.StartAsync(V1);

        await lifecycle.StopAsync();
        var kept = drain.Held;
        await lifecycle.StartAsync(V1);

        kept.Should().Equal(Drained);
        runtime.Restored.Should().Equal(Drained);
        drain.Held.Should().BeNull();
    }

    [Fact]
    public async Task A_drain_over_the_limit_is_refused_and_not_kept()
    {
        var lifecycle = Lifecycle();
        runtime.Captured = new byte[DrainLimits.MaxBytes + 1];
        await lifecycle.StartAsync(V1);

        var stopped = await lifecycle.StopAsync();
        await lifecycle.StartAsync(V1);

        stopped.Should().BeOfType<InstanceState.Stopped>();
        drain.Held.Should().BeNull();
        runtime.Restored.Should().BeEmpty();
    }

    [Fact]
    public async Task A_drain_at_the_limit_is_kept()
    {
        var lifecycle = Lifecycle();
        runtime.Captured = new byte[DrainLimits.MaxBytes];
        await lifecycle.StartAsync(V1);

        await lifecycle.StopAsync();

        drain.Held.Should().HaveCount(DrainLimits.MaxBytes);
    }

    [Fact]
    public async Task A_capture_that_overruns_its_budget_is_given_up_on_the_clock_and_the_stop_goes_on_without_a_drain()
    {
        var lifecycle = Lifecycle();
        await lifecycle.StartAsync(V1);
        runtime.Hold("capture");

        var stop = lifecycle.StopAsync();
        await runtime.Reached("capture");
        clock.Advance(SupervisorTimings.CaptureBudget);
        var state = await stop.WaitAsync(Guard);

        state.Should().BeOfType<InstanceState.Stopped>();
        runtime.Log.Should().Equal("create", "start", "capture", "dispose");
        drain.Held.Should().BeNull();
    }

    [Fact]
    public async Task A_refused_spec_fails_the_start_with_the_refusal_and_creates_nothing()
    {
        specs.Refusal = new Fault(InstanceFaults.NotStartable, "The instance is disabled.", new Dictionary<string, string>());

        var state = await Lifecycle().StartAsync(V1);

        state.Should().BeOfType<InstanceState.Failed>().Which.Fault.Code.Should().Be(InstanceFaults.NotStartable);
        runtime.Log.Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_that_fails_after_the_create_disposes_the_instance()
    {
        runtime.FailOn("start");

        var state = await Lifecycle().StartAsync(V1);

        state.Should().BeOfType<InstanceState.Failed>();
        runtime.Log.Should().Equal("create", "start", "dispose");
    }

    [Fact]
    public async Task A_call_failure_keeps_its_code_and_message_in_the_fault()
    {
        runtime.FailWith("create", new PoolCallException("factory_failed", "The factory failed."));

        var state = await Lifecycle().StartAsync(V1);

        state.Should().BeOfType<InstanceState.Failed>().Which.Fault.Should().BeEquivalentTo(new { Code = "factory_failed", Message = "The factory failed." });
    }

    [Fact]
    public async Task A_stop_whose_dispose_fails_answers_failed_and_the_instance_stays_stoppable()
    {
        var lifecycle = Lifecycle();
        await lifecycle.StartAsync(V1);
        runtime.FailOn("dispose");

        var failed = await lifecycle.StopAsync();
        runtime.FailOn(null);
        var stopped = await lifecycle.StopAsync();

        failed.Should().BeOfType<InstanceState.Failed>().Which.Fault.Code.Should().Be(InstanceFaults.StopFailed);
        stopped.Should().BeOfType<InstanceState.Stopped>();
        lifecycle.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task A_stop_of_an_instance_that_never_ran_keeps_a_drain_an_earlier_stop_left()
    {
        drain.Hold(Drained);

        var state = await Lifecycle().StopAsync();

        state.Should().BeOfType<InstanceState.Stopped>();
        drain.Held.Should().Equal(Drained);
        runtime.Log.Should().BeEmpty();
    }

    [Fact]
    public async Task A_step_that_outruns_its_budget_on_the_clock_fails_the_start_as_a_timeout_and_cleans_up()
    {
        runtime.Hold("create");
        var start = Lifecycle().StartAsync(V1);
        await runtime.Reached("create");

        clock.Advance(SupervisorTimings.StepBudget);
        var state = await start.WaitAsync(Guard);

        state.Should().BeOfType<InstanceState.Failed>().Which.Fault.Code.Should().Be(InstanceFaults.LifecycleTimeout);
        runtime.Log.Should().Equal("create", "dispose");
    }

    [Fact]
    public async Task A_canceled_http_call_during_a_step_is_a_fault_and_not_an_exception_out_of_the_grain()
    {
        runtime.FailWith("create", new TaskCanceledException("The request was canceled."));

        var state = await Lifecycle().StartAsync(V1);

        state.Should().BeOfType<InstanceState.Failed>();
    }

    [Fact]
    public async Task A_failed_discard_of_the_drain_after_a_successful_start_leaves_the_instance_running()
    {
        var lifecycle = Lifecycle();
        drain.Hold(Drained);
        drain.FailDiscard = true;

        var state = await lifecycle.StartAsync(V1);

        state.Should().BeOfType<InstanceState.Running>();
        lifecycle.IsRunning.Should().BeTrue();
        runtime.Log.Should().Equal("create", "start", "restore");
    }

    [Fact]
    public async Task A_restore_that_fails_leaves_the_started_instance_running()
    {
        var lifecycle = Lifecycle();
        drain.Hold(Drained);
        runtime.FailWith("restore", new TaskCanceledException("The restore was canceled."));

        var state = await lifecycle.StartAsync(V1);

        state.Should().BeOfType<InstanceState.Running>();
        lifecycle.IsRunning.Should().BeTrue();
        drain.Held.Should().BeNull();
    }

    [Fact]
    public async Task A_dispose_that_is_canceled_fails_the_stop_and_keeps_the_instance_stoppable()
    {
        var lifecycle = Lifecycle();
        await lifecycle.StartAsync(V1);
        runtime.FailWith("dispose", new TaskCanceledException("The dispose was canceled."));

        var failed = await lifecycle.StopAsync();

        failed.Should().BeOfType<InstanceState.Failed>().Which.Fault.Code.Should().Be(InstanceFaults.StopFailed);
        lifecycle.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task A_step_is_cut_after_thirty_seconds_and_not_before()
    {
        runtime.Hold("create");
        var start = Lifecycle().StartAsync(V1);
        await runtime.Reached("create");

        clock.Advance(TimeSpan.FromSeconds(29));
        var before = start.IsCompleted;
        clock.Advance(TimeSpan.FromSeconds(1));
        var state = await start.WaitAsync(Guard);

        before.Should().BeFalse();
        state.Should().BeOfType<InstanceState.Failed>().Which.Fault.Code.Should().Be(InstanceFaults.LifecycleTimeout);
    }

    [Fact]
    public async Task The_description_of_the_type_the_pool_took_is_sent_with_the_spec_request_of_every_start_and_reload()
    {
        var described = new PluginTypeDescriptor("fixture.plugin", null, new PluginPartsDescriptor([], []));
        runtime.Described = described;
        var lifecycle = Lifecycle();

        await lifecycle.StartAsync(V1);
        specs.LastDescribed.Should().BeSameAs(described);
        runtime.Described = null;
        await lifecycle.ReloadAsync(V2);

        specs.LastDescribed.Should().BeNull();
    }

    [Fact]
    public async Task A_type_the_assembly_does_not_export_is_reported_to_the_backend_with_the_spec_request_and_its_refusal_stands()
    {
        runtime.FailWith("describe", new PoolCallException(PluginCallCodes.TypeNotFound, "The assembly exports no plugin type 'fixture.plugin'."));
        specs.Refusal = new Fault(InstanceFaults.TypeNotFound, "type_not_found: The assembly exports no plugin type 'fixture.plugin'.", new Dictionary<string, string>());

        var state = await Lifecycle().StartAsync(V1);

        specs.LastDescription.Should().Be(new TypeDescription.NotExported(new DescribeRefusal(PluginCallCodes.TypeNotFound, "The assembly exports no plugin type 'fixture.plugin'.")));
        var failed = state.Should().BeOfType<InstanceState.Failed>().Subject;
        failed.Fault.Code.Should().Be(InstanceFaults.TypeNotFound);
        InstanceFaults.IsRefusal(failed.Fault.Code).Should().BeTrue();
    }

    [Theory]
    [InlineData(PluginCallCodes.AssemblyNotLoadable)]
    [InlineData(PluginCallCodes.FactoryFailed)]
    public async Task A_description_the_pool_cannot_take_because_the_build_is_not_loadable_is_a_refusal_and_asks_for_no_spec(string code)
    {
        runtime.FailWith("describe", new PoolCallException(code, "The assembly cannot be loaded."));

        var state = await Lifecycle().StartAsync(V1);

        state.Should().BeOfType<InstanceState.Failed>().Which.Fault.Code.Should().Be(InstanceFaults.NotStartable);
        specs.Pulls.Should().Be(0);
    }

    [Fact]
    public async Task A_start_the_pool_refuses_for_its_python_is_a_refusal_with_that_text_and_a_later_start_can_succeed()
    {
        runtime.FailWith("describe", new PoolCallException(PluginCallCodes.PythonUnfit, "The pool 'main' has no Python."));
        var lifecycle = Lifecycle();

        var refused = await lifecycle.StartAsync(V1);
        runtime.FailOn(null);
        var started = await lifecycle.StartAsync(V1);

        refused.Should().BeOfType<InstanceState.Failed>().Which.Fault.Should().BeEquivalentTo(new { Code = InstanceFaults.NotStartable, Message = "The pool 'main' has no Python." });
        started.Should().BeOfType<InstanceState.Running>();
    }

    [Fact]
    public async Task A_description_that_fails_for_another_reason_is_a_failure_that_is_retried_and_asks_for_no_spec()
    {
        runtime.FailWith("describe", new PoolCallException(PoolCallCodes.SessionEnded, "The call was cut."));

        var state = await Lifecycle().StartAsync(V1);

        var failed = state.Should().BeOfType<InstanceState.Failed>().Subject;
        InstanceFaults.IsRefusal(failed.Fault.Code).Should().BeFalse();
        specs.Pulls.Should().Be(0);
    }

    [Fact]
    public async Task An_instance_keeps_its_incarnation_while_it_runs_and_a_reload_gives_it_a_new_one_and_a_confirmation_refreshes_the_health()
    {
        var lifecycle = Lifecycle();
        var first = (await lifecycle.StartAsync(V1)).Should().BeOfType<InstanceState.Running>().Subject;
        runtime.HealthMessage = "fresh";

        var again = (await lifecycle.StartAsync(V1)).Should().BeOfType<InstanceState.Running>().Subject;
        var third = (await lifecycle.StartAsync(V1)).Should().BeOfType<InstanceState.Running>().Subject;
        var reloaded = (await lifecycle.ReloadAsync(V2)).Should().BeOfType<InstanceState.Running>().Subject;

        again.Incarnation.Should().Be(first.Incarnation);
        third.Incarnation.Should().Be(first.Incarnation);
        again.Facts.ToArray().Should().Equal(first.Facts.ToArray());
        again.Health.Message.Should().Be("fresh");
        first.Health.Message.Should().BeNull();
        reloaded.Incarnation.Should().NotBe(first.Incarnation);
    }

    [Fact]
    public async Task Each_start_and_reload_logs_the_instance_and_its_type_before_plugin_code_runs_and_a_confirmation_logs_nothing()
    {
        var logs = new RecordingLoggerFactory();
        var lifecycle = new InstanceLifecycle(id, runtime, specs, drain, clock, logs.CreateLogger("instance"));
        runtime.Hold("create");
        var start = lifecycle.StartAsync(V1);
        await runtime.Reached("create");
        var beforeTheCreateEnded = logs.Entries;
        runtime.Let("create");
        await start.WaitAsync(Guard);

        await lifecycle.StartAsync(V1);
        var afterTheConfirmation = logs.Entries;
        await lifecycle.ReloadAsync(V2);

        beforeTheCreateEnded.Should().ContainSingle(entry => entry.Level == LogLevel.Information).Which.Message
            .Should().Contain(id.ToString()).And.Contain(V1.PluginTypeId);
        afterTheConfirmation.Should().HaveCount(1);
        logs.Entries.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_confirmation_that_finds_no_slot_in_the_pool_begins_the_instance_again()
    {
        var lifecycle = Lifecycle();
        var first = (await lifecycle.StartAsync(V1)).Should().BeOfType<InstanceState.Running>().Subject;
        runtime.FailWith("health", new PoolCallException(PluginCallCodes.InstanceUnknown, "The instance is not running in this pool."));

        var second = await lifecycle.StartAsync(V1);

        runtime.Log.Should().Equal("create", "start", "create", "start");
        specs.Pulls.Should().Be(2);
        second.Should().BeOfType<InstanceState.Running>().Which.Incarnation.Should().NotBe(first.Incarnation);
        lifecycle.IsRunning.Should().BeTrue();
    }

    [Fact]
    public void The_budgets_of_a_lifecycle_derive_from_its_steps_and_the_waits_above_them_cover_the_worst_case()
    {
        var worstReload = SupervisorTimings.CaptureBudget + (SupervisorTimings.StepsInWorstReload * SupervisorTimings.StepBudget);

        SupervisorTimings.LifecycleBudget.Should().BeGreaterThan(worstReload);
        TimeSpan.Parse(SupervisorTimings.LifecycleCeiling).Should().BeGreaterThan(SupervisorTimings.LifecycleBudget);
        TimeSpan.Parse(SupervisorTimings.OperateCeiling).Should().BeGreaterThan(2 * SupervisorTimings.LifecycleBudget);
    }

    private sealed class FakeDrain : IDrainStore
    {
        public byte[]? Held { get; private set; }

        public List<byte[]> Kept { get; } = [];

        public void Hold(byte[] bytes) => Held = bytes;

        public Task KeepAsync(byte[] state)
        {
            Held = state;
            Kept.Add(state);
            return Task.CompletedTask;
        }

        public bool FailDiscard { get; set; }

        public Task DiscardAsync() =>
            FailDiscard ? Task.FromException(new TaskCanceledException("The storage call was canceled.")) : Clear();

        private Task Clear()
        {
            Held = null;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSpecs : IInstanceSpecs
    {
        private int pulls;

        public int Pulls => Volatile.Read(ref pulls);

        public Fault? Refusal { get; set; }

        public PluginTypeDescriptor? LastDescribed { get; private set; }

        public TypeDescription? LastDescription { get; private set; }

        public Task<InstanceSpecResult> PullAsync(Guid instanceId, InstanceBuild build, TypeDescription description, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref pulls);
            LastDescription = description;
            LastDescribed = (description as TypeDescription.Described)?.Descriptor;
            InstanceSpecResult result = Refusal is { } fault
                ? new InstanceSpecResult.Refused(fault)
                : new InstanceSpecResult.Spec(new CreateInstanceRequest(
                    instanceId,
                    Guid.NewGuid(),
                    new Dictionary<string, string>(),
                    new ScopeGrant(build.PluginTypeId, "Plugin.dll", build.AssemblySha256, "replica", [], false, [], 2, [], null, 100, null)));
            return Task.FromResult(result);
        }
    }

    private sealed class FakeRuntime : IInstanceRuntime
    {
        private readonly object gate = new();
        private readonly List<string> log = [];
        private readonly Dictionary<string, TaskCompletionSource> holds = [];
        private readonly Dictionary<string, TaskCompletionSource> reached = [];
        private readonly Dictionary<string, Exception> failures = [];

        public byte[]? Captured { get; set; }

        public void Feed(Guid instanceId, FeedDelivery delivery)
        {
        }

        public List<byte> Restored { get; } = [];

        public IReadOnlyList<string> Log
        {
            get
            {
                lock (gate)
                {
                    return [.. log];
                }
            }
        }

        public Task Reached(string step)
        {
            lock (gate)
            {
                return ReachedSignal(step).Task.WaitAsync(Guard);
            }
        }

        public void Hold(string step)
        {
            lock (gate)
            {
                holds[step] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void Let(string step)
        {
            lock (gate)
            {
                holds.Remove(step, out var held);
                held?.TrySetResult();
            }
        }

        public void FailOn(string? step) => FailWith(step, new InvalidOperationException($"{step} failed."));

        public void FailWith(string? step, Exception exception)
        {
            lock (gate)
            {
                failures.Clear();
                if (step is not null)
                {
                    failures[step] = exception;
                }
            }
        }

        public PluginTypeDescriptor? Described { get; set; }

        public TaskCompletionSource<Fault> End { get; private set; } = new();

        public Task<Fault> EndOf(Guid instanceId) => (End = new TaskCompletionSource<Fault>()).Task;

        public Task<PluginTypeDescriptor?> DescribeAsync(InstanceBuild build, string? home, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                return failures.TryGetValue("describe", out var failure)
                    ? Task.FromException<PluginTypeDescriptor?>(failure)
                    : Task.FromResult(Described);
            }
        }

        public Task<InstanceCapabilities> CreateAsync(CreateInstanceRequest spec, CancellationToken cancellationToken) =>
            StepAsync("create", () => new InstanceCapabilities(["input", "drain"], new InstanceFacts(null, null, null, "1.0.0")), cancellationToken);

        public Task<PluginHealthReport> StartAsync(Guid instanceId, CancellationToken cancellationToken) =>
            StepAsync("start", () => new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), cancellationToken);

        public async Task<byte[]?> CaptureDrainAsync(Guid instanceId, CancellationToken cancellationToken)
        {
            return await StepAsync("capture", () => Captured, cancellationToken);
        }

        public Task RestoreDrainAsync(Guid instanceId, byte[] state, CancellationToken cancellationToken)
        {
            Restored.AddRange(state);
            return StepAsync("restore", () => 0, cancellationToken);
        }

        public Task DisposeAsync(Guid instanceId, CancellationToken cancellationToken) => StepAsync("dispose", () => 0, cancellationToken);

        public string? HealthMessage { get; set; }

        public Task<PluginHealthReport> HealthAsync(Guid instanceId, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                return failures.TryGetValue("health", out var failure)
                    ? Task.FromException<PluginHealthReport>(failure)
                    : Task.FromResult(new PluginHealthReport(PluginHealthStatus.Healthy, HealthMessage, DateTimeOffset.UnixEpoch));
            }
        }

        private TaskCompletionSource ReachedSignal(string step)
        {
            if (!reached.TryGetValue(step, out var signal))
            {
                reached[step] = signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return signal;
        }

        private async Task<T> StepAsync<T>(string step, Func<T> result, CancellationToken cancellationToken = default)
        {
            TaskCompletionSource? hold;
            lock (gate)
            {
                log.Add(step);
                ReachedSignal(step).TrySetResult();
                hold = holds.GetValueOrDefault(step);
            }

            if (hold is not null)
            {
                await hold.Task.WaitAsync(cancellationToken);
            }

            lock (gate)
            {
                if (failures.TryGetValue(step, out var failure))
                {
                    throw failure;
                }
            }

            return result();
        }
    }
}
