#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

internal static class StartRefusals
{
    public static readonly IReadOnlyDictionary<Type, (WorkflowStartRefusalReason Reason, Func<Guid, Exception> Make)> Types =
        new Dictionary<Type, (WorkflowStartRefusalReason, Func<Guid, Exception>)>
        {
            [typeof(WorkflowDoesNotCompileException)] = (WorkflowStartRefusalReason.DoesNotCompile, id => DoesNotCompile(id, versionId: id, "block-type-unknown")),
            [typeof(WorkflowCompilationUnansweredException)] = (WorkflowStartRefusalReason.CompilationUnanswered, id => Unanswered(id, versionId: id, new TimeoutException())),
            [typeof(WorkflowValidationException)] = (WorkflowStartRefusalReason.NotRunnable, _ => new WorkflowValidationException("Workflow has no published version.")),
            [typeof(WorkflowScriptingPermissionException)] = (WorkflowStartRefusalReason.OwnerMayNotScript, _ => new WorkflowScriptingPermissionException()),
            [typeof(WorkflowNotFoundException)] = (WorkflowStartRefusalReason.WorkflowNotFound, id => new WorkflowNotFoundException(id)),
            [typeof(WorkflowConcurrencyException)] = (WorkflowStartRefusalReason.QueueFull, id => new WorkflowConcurrencyException(id, "Queued", "errored", "The queue is full.")),
            [typeof(ReeveWorkflow.Core.Execution.WorkflowStartRefusedException)] = (WorkflowStartRefusalReason.NotRunnable, id => HostRefused(id)),
            [typeof(WorkflowStartFindingsException)] = (WorkflowStartRefusalReason.ValidationRefused, id => new WorkflowStartFindingsException(
                id, id, WorkflowFailureReasons.NodeValidationRefused, [new WorkflowValidationFinding("fixture.refused", "n1 is refused") { NodeId = "n1" }])),
        };

    public static readonly IReadOnlyDictionary<Type, string> NotRefusals = new Dictionary<Type, string>
    {
        [typeof(WorkflowCallDepthExceededException)] = "admission throws it only for a pinned call depth; no door pins",
        [typeof(PinnedWorkflowVersionNotFoundException)] = "admission throws it only for a pinned version; no door pins",
        [typeof(CompilationFaultException)] = "admission wraps a compile fault in the unanswered refusal",
        [typeof(CompilationStoreUnavailableException)] = "admission wraps a compile fault in the unanswered refusal",
        [typeof(WorkflowConfigValueNotAllowedException)] = "thrown by a running run, at the node whose value is not allowed",
        [typeof(SubCanvasRethrowException)] = "thrown by a running run",
        [typeof(SuspendPayloadTooLargeException)] = "thrown by a running run",
        [typeof(SuspendedWorkflowException)] = "thrown by a running run",
        [typeof(WorkflowCheckpointNotWrittenException)] = "thrown by a running run",
        [typeof(WorkflowContinuationDivergedException)] = "thrown by a running run",
        [typeof(InvalidBlockTypeException)] = "thrown by a running run",
        [typeof(InvalidWorkflowDefinitionException)] = "thrown by a running run",
        [typeof(WorkflowNodeExecutionException)] = "thrown by a running run",
        [typeof(WorkflowNodeOutputTooLargeException)] = "thrown by a running run, at the node whose output is past the cap",
        [typeof(WorkflowOutputTypeMismatchException)] = "thrown by a running run, at the node whose output is not of its term",
        [typeof(WorkflowRequiredInputAbsentException)] = "thrown by a running run, at the node a required value never reached",
        [typeof(WorkflowRunBudgetLostException)] = "thrown by a running run",
        [typeof(WorkflowRunNotRecordedException)] = "a run whose row could not be written: a fault, not a verdict",
        [typeof(WorkflowRunOwnershipLostException)] = "thrown by a running run",
        [typeof(WorkflowRunCancelledException)] = "thrown by a running run that something else cancelled",
        [typeof(WorkflowRunTimedOutException)] = "thrown by a running run its own timeout stopped",
        [typeof(WorkflowSupersededException)] = "a running run superseded by a newer Restart start",
        [typeof(WorkflowSuspendException)] = "thrown by a running run",
        [typeof(MachineRunStoreException)] = "a refusal of the machine run store: a fault, not a verdict",
        [typeof(WorkflowExecutionNotFoundException)] = "the catalog's read, never a start's",
        [typeof(WorkflowVersionNotFoundException)] = "the catalog's read, never a start's",
        [typeof(ExpressionEvaluationException)] = "thrown by a running run",
        [typeof(ExpressionSyntaxException)] = "thrown by a running run",
        [typeof(WorkflowSecretSaveRefusedException)] = "thrown by a save of a definition, never a start's",
        [typeof(WorkflowSecretRefusedException)] = "thrown by a host codec refusing a save, never a start's",
        [typeof(WorkflowSecretUnresolvedException)] = "thrown by a running run, at the block that reveals the secret",
    };

    public static TheoryData<Type> All() => [.. Types.Keys];

    public static WorkflowDoesNotCompileException DoesNotCompile(Guid workflowId, Guid versionId, string ruleId) =>
        new([new CompilationDiagnostic(ruleId, $"{ruleId} at n1", NodeId: "n1")], workflowId, versionId);

    public static ReeveWorkflow.Core.Execution.WorkflowStartRefusedException HostRefused(Guid workflowId) =>
        new(workflowId, "workflow-disabled", "Workflow is switched off.");

    public static ReeveWorkflow.Core.Execution.WorkflowStartRefusedException AdmissionFault(Guid workflowId) =>
        new(workflowId, WorkflowStartRefusalCodes.AdmissionFaulted, "The start could not be admitted.", new TimeoutException());

    public static WorkflowCompilationUnansweredException Unanswered(Guid workflowId, Guid versionId, Exception fault) =>
        new(workflowId, versionId, fault);

    public static void RefuseEveryStartWith(IWorkflowEngine engine, Func<Exception> refusal) =>
        engine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyDictionary<string, object?>>>(call =>
            {
                var thrown = refusal();
                var workflowId = call.ArgAt<Guid>(0);
                WorkflowRunObservationScope.Consume()?.OnAdmissionDecided?.Invoke(thrown is WorkflowConcurrencyException
                    ? new WorkflowAdmissionDecision(workflowId, WorkflowAdmissionDecisionKind.Refused) { Outcome = "errored", Exception = thrown }
                    : new WorkflowAdmissionDecision(workflowId, WorkflowAdmissionDecisionKind.Failed) { Exception = thrown });
                return Task.FromException<IReadOnlyDictionary<string, object?>>(thrown);
            });

    public sealed class RecordingLogger<T> : ILogger<T>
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
}

public sealed class WorkflowStartRefusalTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private readonly IWorkflowEngine _engine = Substitute.For<IWorkflowEngine>();
    private readonly StartRefusals.RecordingLogger<WorkflowStartRefusalTests> _log = new();
    private readonly WorkflowStartRefusalLog _starts = new();
    private readonly Guid _workflowId = Guid.NewGuid();

    [Fact]
    public void Every_exception_the_engines_assembly_declares_is_a_start_refusal_or_named_as_not_one()
    {
        var declared = typeof(WorkflowRunAdmission).Assembly.GetExportedTypes()
            .Where(type => typeof(Exception).IsAssignableFrom(type))
            .ToHashSet();

        declared.Should().BeEquivalentTo(StartRefusals.Types.Keys.Concat(StartRefusals.NotRefusals.Keys),
            "a door must know whether what admission throws is a verdict to say once or a fault to report");
    }

    [Fact]
    public void A_start_the_hook_could_not_answer_is_an_unanswered_admission_and_one_it_refused_is_not_runnable()
    {
        WorkflowStartRefusal.Of(_workflowId, StartRefusals.AdmissionFault(_workflowId))!.Reason
            .Should().Be(WorkflowStartRefusalReason.AdmissionUnanswered);
        WorkflowStartRefusal.Of(_workflowId, StartRefusals.HostRefused(_workflowId))!.Reason
            .Should().Be(WorkflowStartRefusalReason.NotRunnable);
    }

    [Theory]
    [MemberData(nameof(StartRefusals.All), MemberType = typeof(StartRefusals))]
    public async Task A_start_refused_the_same_way_three_times_is_answered_refused_each_time_and_logged_once_at_warning(Type type)
    {
        var (reason, make) = StartRefusals.Types[type];
        StartRefusals.RefuseEveryStartWith(_engine, () => make(_workflowId));

        var answers = new List<WorkflowStartAnswer>();
        for (var start = 0; start < 3; start++)
            answers.Add(await StartAsync());

        answers.Should().NotBeEmpty().And.AllSatisfy(answer => answer.Should().BeOfType<WorkflowStartAnswer.Refused>()
            .Which.Refusal.Reason.Should().Be(reason));
        _log.At(LogLevel.Error).Should().BeEmpty("a refusal is a verdict about the workflow, not a fault of this start");
        var line = _log.At(LogLevel.Warning).Should().ContainSingle().Which;
        line.Should().Contain(_workflowId.ToString());
        if (answers[0] is WorkflowStartAnswer.Refused { Refusal.HasHistoryRow: false })
            line.Should().Contain("No run history row", "after this line nothing else records such a start");
    }

    [Theory]
    [MemberData(nameof(StartRefusals.All), MemberType = typeof(StartRefusals))]
    public async Task The_same_refusal_after_an_admitted_start_is_logged_again(Type type)
    {
        StartRefusals.RefuseEveryStartWith(_engine, () => StartRefusals.Types[type].Make(_workflowId));
        await StartAsync();
        AdmitEveryStart();
        await StartAsync();
        StartRefusals.RefuseEveryStartWith(_engine, () => StartRefusals.Types[type].Make(_workflowId));
        await StartAsync();

        _log.At(LogLevel.Warning).Should().HaveCount(2);
    }

    [Theory]
    [MemberData(nameof(StartRefusals.All), MemberType = typeof(StartRefusals))]
    public async Task A_refusal_typed_exception_thrown_after_the_run_was_admitted_reaches_the_door(Type type)
    {
        var thrown = StartRefusals.Types[type].Make(_workflowId);
        _engine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyDictionary<string, object?>>>(_ =>
            {
                WorkflowRunObservationScope.Consume()?.OnAdmissionDecided?.Invoke(
                    new WorkflowAdmissionDecision(_workflowId, WorkflowAdmissionDecisionKind.Admitted));
                return Task.FromException<IReadOnlyDictionary<string, object?>>(thrown);
            });

        var act = StartAsync;

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(thrown, "a run that exists failed; that is no refusal");
        _log.At(LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task A_newly_published_version_refused_for_the_same_problems_is_logged_again()
    {
        var next = Guid.NewGuid();
        StartRefusals.RefuseEveryStartWith(_engine, () => StartRefusals.DoesNotCompile(_workflowId, next, "block-type-unknown"));

        await StartAsync();
        next = Guid.NewGuid();
        await StartAsync();

        _log.At(LogLevel.Warning).Should().HaveCount(2, "each version is its own verdict");
    }

    [Fact]
    public async Task An_unanswered_compile_is_logged_again_for_another_version_or_another_fault()
    {
        var version = Guid.NewGuid();
        Exception fault = new TimeoutException();
        StartRefusals.RefuseEveryStartWith(_engine, () => StartRefusals.Unanswered(_workflowId, version, fault));

        await StartAsync();
        await StartAsync();
        version = Guid.NewGuid();
        await StartAsync();
        fault = new InvalidOperationException();
        await StartAsync();

        _log.At(LogLevel.Warning).Should().HaveCount(3, "the same fault on the same version is one verdict; a new version or fault is news");
    }

    [Theory]
    [MemberData(nameof(StartRefusals.All), MemberType = typeof(StartRefusals))]
    public async Task A_refused_debug_start_ends_its_session_and_tells_the_watcher_before_it_answers(Type type)
    {
        await using var debug = await DebugDoor.CreateAsync(_engine);
        StartRefusals.RefuseEveryStartWith(_engine, () => StartRefusals.Types[type].Make(debug.WorkflowId));

        var decision = await debug.Starts.StartAsync(debug.SessionId, debug.WorkflowId, null, CancellationToken.None);

        decision.Exception.Should().BeOfType(type, "the refusal is answered to the caller");
        (await debug.StatusAsync()).Should().Be(WorkflowDebugSessionStatus.Cancelled);
        await debug.Notifier.Received(1).NotifyCompletedAsync(debug.SessionId, "Cancelled", Arg.Any<CancellationToken>());
        debug.Log.At(LogLevel.Warning).Should().ContainSingle();
    }

    [Fact]
    public async Task A_debug_start_the_run_mode_refuses_is_answered_refused_with_its_session_ended()
    {
        await using var debug = await DebugDoor.CreateAsync(_engine);
        _engine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                WorkflowRunObservationScope.Consume()?.OnAdmissionDecided?.Invoke(
                    new WorkflowAdmissionDecision(debug.WorkflowId, WorkflowAdmissionDecisionKind.Refused)
                    {
                        Outcome = "skipped", Reason = "single_mode_already_running",
                    });
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
            });

        var decision = await debug.Starts.StartAsync(debug.SessionId, debug.WorkflowId, null, CancellationToken.None);

        decision.Kind.Should().Be(WorkflowAdmissionDecisionKind.Refused);
        (await debug.StatusAsync()).Should().Be(WorkflowDebugSessionStatus.Cancelled);
        await debug.Notifier.Received(1).NotifyCompletedAsync(debug.SessionId, "Cancelled", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_debug_start_hands_the_engine_the_inputs_it_was_given()
    {
        await using var debug = await DebugDoor.CreateAsync(_engine);
        IReadOnlyDictionary<string, object?>? received = null;
        _engine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                received = call.Arg<IReadOnlyDictionary<string, object?>?>();
                WorkflowRunObservationScope.Consume()?.OnAdmissionDecided?.Invoke(
                    new WorkflowAdmissionDecision(debug.WorkflowId, WorkflowAdmissionDecisionKind.Admitted));
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
            });

        await debug.Starts.StartAsync(
            debug.SessionId, debug.WorkflowId, new Dictionary<string, object?> { ["count"] = 3 }, CancellationToken.None);

        received.Should().ContainKey("count").WhoseValue.Should().Be(3);
    }

    [Fact]
    public async Task A_queued_debug_start_dropped_at_its_turn_ends_its_session()
        => await QueuedThenAsync(() => Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>()));

    [Fact]
    public async Task A_queued_debug_start_whose_overflow_errors_at_its_turn_ends_its_session_and_is_logged()
    {
        var debug = await QueuedThenAsync(() => Task.FromException<IReadOnlyDictionary<string, object?>>(
            new WorkflowConcurrencyException(Guid.NewGuid(), "Queued", "errored", "The queue is full.")));
        debug.Log.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain(nameof(WorkflowStartRefusalReason.QueueFull));
    }

    private async Task<DebugDoor> QueuedThenAsync(Func<Task<IReadOnlyDictionary<string, object?>>> turn)
    {
        var debug = await DebugDoor.CreateAsync(_engine);
        var yourTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _engine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                WorkflowRunObservationScope.Consume()?.OnAdmissionDecided?.Invoke(
                    new WorkflowAdmissionDecision(debug.WorkflowId, WorkflowAdmissionDecisionKind.Queued) { Outcome = "queued" });
                await yourTurn.Task;
                return await turn();
            });
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        debug.Notifier.NotifyCompletedAsync(debug.SessionId, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                ended.TrySetResult();
                return Task.CompletedTask;
            });

        var decision = await debug.Starts.StartAsync(debug.SessionId, debug.WorkflowId, null, CancellationToken.None);
        decision.Kind.Should().Be(WorkflowAdmissionDecisionKind.Queued, "a queued start is answered 202 while it waits");
        (await debug.StatusAsync()).Should().Be(WorkflowDebugSessionStatus.Idle, "it may still run");

        yourTurn.SetResult();
        await ended.Task.WaitAsync(Patience);

        (await debug.StatusAsync()).Should().Be(WorkflowDebugSessionStatus.Cancelled, "no run will ever bind it");
        await debug.Notifier.Received(1).NotifyCompletedAsync(debug.SessionId, "Cancelled", Arg.Any<CancellationToken>());
        return debug;
    }

    private Task<WorkflowStartAnswer> StartAsync() =>
        _starts.StartAsync(_engine, _log, new WorkflowStart(_workflowId), CancellationToken.None);

    private void AdmitEveryStart() =>
        _engine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                WorkflowRunObservationScope.Consume()?.OnAdmissionDecided?.Invoke(
                    new WorkflowAdmissionDecision(_workflowId, WorkflowAdmissionDecisionKind.Admitted));
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
            });

    private sealed class DebugDoor : IAsyncDisposable
    {
        private readonly ServiceProvider _services;

        private DebugDoor(ServiceProvider services, IWorkflowEngine engine)
        {
            _services = services;
            Starts = new WorkflowDebugStarts(engine, services.GetRequiredService<IServiceScopeFactory>(), Notifier,
                Substitute.For<ISystemClock>(), Log);
        }

        public Guid SessionId { get; } = Guid.NewGuid();

        public Guid WorkflowId { get; } = Guid.NewGuid();

        public IWorkflowDebugNotifier Notifier { get; } = Substitute.For<IWorkflowDebugNotifier>();

        public StartRefusals.RecordingLogger<WorkflowDebugStarts> Log { get; } = new();

        public WorkflowDebugStarts Starts { get; }

        public static async Task<DebugDoor> CreateAsync(IWorkflowEngine engine)
        {
            var store = Guid.NewGuid().ToString();
            var services = new ServiceCollection()
                .AddDbContext<WorkflowDbContext>(options => options.UseInMemoryDatabase(store))
                .BuildServiceProvider();
            var door = new DebugDoor(services, engine);
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
            db.WorkflowDebugSessions.Add(new WorkflowDebugSession(door.SessionId, door.WorkflowId, Guid.NewGuid(), DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
            return door;
        }

        public async Task<WorkflowDebugSessionStatus> StatusAsync()
        {
            await using var scope = _services.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowDebugSessions
                .SingleAsync(s => s.Id == SessionId)).Status;
        }

        public ValueTask DisposeAsync() => _services.DisposeAsync();
    }
}
