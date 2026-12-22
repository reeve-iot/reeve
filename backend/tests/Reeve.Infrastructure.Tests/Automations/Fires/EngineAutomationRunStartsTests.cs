using System.Collections.Concurrent;
using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Tests.Plugins;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Fires;

public sealed class EngineAutomationRunStartsTests : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly DateTimeOffset Occurred = DateTimeOffset.Parse("2026-09-10T07:00:00Z");

    private readonly IWorkflowEngine _engine = Substitute.For<IWorkflowEngine>();
    private readonly CancellationTokenSource _stopping = new();
    private readonly StartRefusals.RecordingLogger<EngineAutomationRunStarts> _log = new();
    private readonly ConcurrentQueue<(WorkflowFire Fire, IReadOnlyDictionary<string, object?>? Inputs)> _executed = new();
    private readonly TaskCompletionSource _runsEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ServiceProvider _services =
        new ServiceCollection().AddWorkflowContextOver(Guid.NewGuid().ToString()).BuildServiceProvider();
    private readonly EngineAutomationRunStarts _starts;

    public EngineAutomationRunStartsTests()
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Occurred);
        _starts = new EngineAutomationRunStarts(
            _engine,
            new DroppedPayloadKeyNotes(
                _services.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<DroppedPayloadKeyNotes>.Instance),
            lifetime, _log);
    }

    [Theory]
    [InlineData(WorkflowAdmissionDecisionKind.Admitted)]
    [InlineData(WorkflowAdmissionDecisionKind.Queued)]
    public async Task A_start_answers_with_the_decision_while_the_run_still_goes_on(WorkflowAdmissionDecisionKind kind)
    {
        EngineDecides(kind, async token => await _runsEnd.Task.WaitAsync(token));

        var decision = await _starts.StartAsync(Start(), CancellationToken.None).WaitAsync(Patience);

        decision.Kind.Should().Be(kind);
        var stop = _starts.StopAsync(CancellationToken.None);
        stop.IsCompleted.Should().BeFalse("the run has not ended");
        _runsEnd.SetResult();
        await stop.WaitAsync(Patience);
    }

    [Fact]
    public async Task The_run_gets_the_fire_its_time_and_the_inputs_and_no_key_to_collapse_it_with_another()
    {
        EngineDecides(WorkflowAdmissionDecisionKind.Admitted);
        var start = Start() with
        {
            Payload = new Dictionary<string, object?> { ["zone"] = "porch" },
            InputParametersJson = """{"Room":"hall"}""",
        };

        await _starts.StartAsync(start, CancellationToken.None).WaitAsync(Patience);

        var (fire, inputs) = _executed.Should().ContainSingle().Subject;
        fire.AutomationId.Should().Be(start.AutomationId);
        fire.TriggerId.Should().Be(start.TriggerId);
        fire.FiredAtUtc.Should().Be(Occurred);
        fire.Payload.Should().Equal(start.Payload);
        fire.DedupKey.Should().BeNull();
        inputs!["Room"]!.ToString().Should().Be("hall");
    }

    [Fact]
    public async Task A_run_starts_outside_the_scheduler_of_its_caller()
    {
        TaskScheduler? seen = null;
        EngineDecides(WorkflowAdmissionDecisionKind.Admitted, _ =>
        {
            seen = TaskScheduler.Current;
            return Task.CompletedTask;
        });
        var callers = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;

        await Task.Factory.StartNew(
            () => _starts.StartAsync(Start(), CancellationToken.None), CancellationToken.None, TaskCreationOptions.None, callers)
            .Unwrap().WaitAsync(Patience);
        await _starts.StopAsync(CancellationToken.None).WaitAsync(Patience);

        seen.Should().BeSameAs(TaskScheduler.Default);
    }

    [Fact]
    public async Task A_refused_start_is_answered_as_refused_and_logged_once()
    {
        StartRefusals.RefuseEveryStartWith(_engine, () => new WorkflowValidationException("Workflow has no published version."));
        var start = Start();

        (await _starts.StartAsync(start, CancellationToken.None).WaitAsync(Patience)).Kind.Should().Be(WorkflowAdmissionDecisionKind.Refused);
        (await _starts.StartAsync(start, CancellationToken.None).WaitAsync(Patience)).Kind.Should().Be(WorkflowAdmissionDecisionKind.Refused);

        _log.At(LogLevel.Warning).Should().ContainSingle();
    }

    [Fact]
    public async Task A_start_the_run_mode_refuses_keeps_the_engines_reason()
    {
        _engine.ExecuteAsync(default, default, default, default, default, default, default).ReturnsForAnyArgs(call =>
        {
            WorkflowRunObservationScope.Consume()!.OnAdmissionDecided!(
                new WorkflowAdmissionDecision(call.ArgAt<Guid>(0), WorkflowAdmissionDecisionKind.Refused) { Reason = "single_mode_already_running" });
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
        });

        var decision = await _starts.StartAsync(Start(), CancellationToken.None).WaitAsync(Patience);

        decision.Kind.Should().Be(WorkflowAdmissionDecisionKind.Refused);
        decision.Reason.Should().Be("single_mode_already_running");
    }

    [Fact]
    public async Task A_fault_before_the_decision_reaches_the_caller()
    {
        var fault = new TimeoutException("the run store did not answer");
        StartRefusals.RefuseEveryStartWith(_engine, () => fault);

        var act = () => _starts.StartAsync(Start(), CancellationToken.None).WaitAsync(Patience);

        (await act.Should().ThrowAsync<TimeoutException>()).Which.Should().BeSameAs(fault);
    }

    [Fact]
    public async Task An_admission_that_could_not_be_answered_reaches_the_caller()
    {
        var start = Start();
        Exception fault = StartRefusals.AdmissionFault(start.WorkflowId);
        StartRefusals.RefuseEveryStartWith(_engine, () => fault);
        var act = () => _starts.StartAsync(start, CancellationToken.None).WaitAsync(Patience);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(fault);

        fault = StartRefusals.Unanswered(start.WorkflowId, Guid.NewGuid(), new TimeoutException());
        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(fault);
    }

    [Fact]
    public async Task A_run_that_fails_after_its_admission_is_logged_and_its_caller_has_its_answer()
    {
        EngineDecides(WorkflowAdmissionDecisionKind.Admitted, _ => throw new InvalidOperationException("the lamp fell off"));

        (await _starts.StartAsync(Start(), CancellationToken.None).WaitAsync(Patience)).Kind.Should().Be(WorkflowAdmissionDecisionKind.Admitted);
        await _starts.StopAsync(CancellationToken.None).WaitAsync(Patience);

        _log.At(LogLevel.Error).Should().ContainSingle();
    }

    [Fact]
    public async Task The_history_of_the_run_names_the_payload_keys_it_did_not_get()
    {
        var executionLogId = Guid.NewGuid();
        EngineDecides(WorkflowAdmissionDecisionKind.Admitted, _ => Task.CompletedTask, executionLogId);

        await _starts.StartAsync(Start() with { DroppedKeys = "image (too large)" }, CancellationToken.None).WaitAsync(Patience);
        await _starts.StopAsync(CancellationToken.None).WaitAsync(Patience);

        await using var scope = _services.CreateAsyncScope();
        var note = await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionLogEntries.SingleAsync();
        note.ExecutionLogId.Should().Be(executionLogId);
        note.Message.Should().Contain("image (too large)");
    }

    [Fact]
    public async Task A_start_above_the_limit_waits_until_a_run_ends()
    {
        var firstRunEnds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var begun = 0;
        EngineDecides(WorkflowAdmissionDecisionKind.Admitted, token =>
            Interlocked.Increment(ref begun) == 1 ? firstRunEnds.Task.WaitAsync(token) : _runsEnd.Task.WaitAsync(token));
        for (var run = 0; run < EngineAutomationRunStarts.MaxRunning; run++)
            await _starts.StartAsync(Start(), CancellationToken.None).WaitAsync(Patience);

        using var impatient = new CancellationTokenSource();
        var givenUp = _starts.StartAsync(Start(), impatient.Token);
        var waiting = _starts.StartAsync(Start(), CancellationToken.None);
        givenUp.IsCompleted.Should().BeFalse();
        waiting.IsCompleted.Should().BeFalse();

        await impatient.CancelAsync();
        await FluentActions.Awaiting(() => givenUp.WaitAsync(Patience)).Should().ThrowAsync<OperationCanceledException>();
        _executed.Should().HaveCount(EngineAutomationRunStarts.MaxRunning, "a start that gave up waiting never reached the engine");

        firstRunEnds.SetResult();
        (await waiting.WaitAsync(Patience)).Kind.Should().Be(WorkflowAdmissionDecisionKind.Admitted);
        _runsEnd.SetResult();
    }

    [Fact]
    public async Task A_stopping_host_cancels_its_runs_waits_for_them_and_refuses_new_starts()
    {
        EngineDecides(WorkflowAdmissionDecisionKind.Admitted, async token => await _runsEnd.Task.WaitAsync(token));
        await _starts.StartAsync(Start(), CancellationToken.None).WaitAsync(Patience);

        await _stopping.CancelAsync();
        await _starts.StopAsync(CancellationToken.None).WaitAsync(Patience);

        var act = () => _starts.StartAsync(Start(), CancellationToken.None).WaitAsync(Patience);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*stopping*");
        _executed.Should().ContainSingle();
        _log.At(LogLevel.Error).Should().BeEmpty();
        _log.At(LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task The_span_of_a_run_belongs_to_the_trace_of_its_caller()
    {
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == WorkflowTelemetryNames.ActivitySource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        EngineDecides(WorkflowAdmissionDecisionKind.Admitted);
        var start = Start();

        using var caller = new Activity("caller").Start();
        await _starts.StartAsync(start, CancellationToken.None).WaitAsync(Patience);
        await Spin.UntilAsync(() => spans.Any(IsOfTheStart), Patience);

        spans.Single(IsOfTheStart).TraceId.Should().Be(caller.TraceId);

        bool IsOfTheStart(Activity span) => (string?)span.GetTagItem("trigger.id") == start.TriggerId.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        _runsEnd.TrySetResult();
        await _starts.StopAsync(CancellationToken.None).WaitAsync(Patience);
        _stopping.Dispose();
        await _services.DisposeAsync();
    }

    private static AutomationRunStart Start() =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Occurred, Payload: null, InputParametersJson: null, RecordLogEntries: false, DroppedKeys: null);

    private void EngineDecides(
        WorkflowAdmissionDecisionKind kind, Func<CancellationToken, Task>? run = null, Guid? executionLogId = null)
    {
        _engine.ExecuteAsync(default, default, default, default, default, default, default)
            .ReturnsForAnyArgs(call => ExecuteAsync(
                call.ArgAt<Guid>(0), call.ArgAt<WorkflowFire>(1), call.ArgAt<IReadOnlyDictionary<string, object?>?>(2), call.ArgAt<CancellationToken>(6)));

        async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            Guid workflowId, WorkflowFire fire, IReadOnlyDictionary<string, object?>? inputs, CancellationToken cancellationToken)
        {
            _executed.Enqueue((fire, inputs));
            if (executionLogId is { } logId)
                WorkflowSubRunOutcomeScope.Current!.Report(false, logId);
            WorkflowRunObservationScope.Consume()!.OnAdmissionDecided!(new WorkflowAdmissionDecision(workflowId, kind));
            if (run is not null)
                await run(cancellationToken);
            return new Dictionary<string, object?>();
        }
    }
}
