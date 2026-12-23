#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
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
    public void A_start_refused_the_same_way_three_times_is_logged_once_at_warning(Type type)
    {
        var (reason, make) = StartRefusals.Types[type];

        for (var start = 0; start < 3; start++)
        {
            var refusal = WorkflowStartRefusal.Of(_workflowId, make(_workflowId))!;
            refusal.Reason.Should().Be(reason);
            _starts.Say(_log, refusal, triggerId: null);
        }

        _log.At(LogLevel.Error).Should().BeEmpty("a refusal is a verdict about the workflow, not a fault of this start");
        var line = _log.At(LogLevel.Warning).Should().ContainSingle().Which;
        line.Should().Contain(_workflowId.ToString());
        if (WorkflowStartRefusal.Of(_workflowId, make(_workflowId)) is { HasHistoryRow: false })
            line.Should().Contain("No run history row", "after this line nothing else records such a start");
    }

    [Theory]
    [MemberData(nameof(StartRefusals.All), MemberType = typeof(StartRefusals))]
    public void The_same_refusal_after_an_admitted_start_is_logged_again(Type type)
    {
        Say(StartRefusals.Types[type].Make(_workflowId));
        _starts.Admitted(_workflowId);
        Say(StartRefusals.Types[type].Make(_workflowId));

        _log.At(LogLevel.Warning).Should().HaveCount(2);
    }

    [Fact]
    public void A_newly_published_version_refused_for_the_same_problems_is_logged_again()
    {
        Say(StartRefusals.DoesNotCompile(_workflowId, Guid.NewGuid(), "block-type-unknown"));
        Say(StartRefusals.DoesNotCompile(_workflowId, Guid.NewGuid(), "block-type-unknown"));

        _log.At(LogLevel.Warning).Should().HaveCount(2, "each version is its own verdict");
    }

    [Fact]
    public void An_unanswered_compile_is_logged_again_for_another_version_or_another_fault()
    {
        var version = Guid.NewGuid();

        Say(StartRefusals.Unanswered(_workflowId, version, new TimeoutException()));
        Say(StartRefusals.Unanswered(_workflowId, version, new TimeoutException()));
        version = Guid.NewGuid();
        Say(StartRefusals.Unanswered(_workflowId, version, new TimeoutException()));
        Say(StartRefusals.Unanswered(_workflowId, version, new InvalidOperationException()));

        _log.At(LogLevel.Warning).Should().HaveCount(3, "the same fault on the same version is one verdict; a new version or fault is news");
    }

    private void Say(Exception thrown) => _starts.Say(_log, WorkflowStartRefusal.Of(_workflowId, thrown)!, triggerId: null);
}
