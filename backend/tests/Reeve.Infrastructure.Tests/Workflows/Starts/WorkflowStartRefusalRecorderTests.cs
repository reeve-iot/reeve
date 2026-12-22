#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Workflows;
using Reeve.Infrastructure.Workflows.Starts;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Tests.Workflows.Starts;

public sealed class WorkflowStartRefusalRecorderTests
{
    private static readonly DateTimeOffset Now = new(2027, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly StartScope world = new();
    private readonly List<WorkflowExecutionLog> rows = [];
    private readonly List<WorkflowExecutionLogEntry> entries = [];
    private readonly Guid rootVersionId = Guid.NewGuid();
    private readonly WorkflowStartCommand command = new(Guid.NewGuid())
    {
        Fire = new WorkflowFire { AutomationId = Guid.NewGuid(), TriggerId = Guid.NewGuid() },
    };

    private readonly WorkflowStartRefusalRecorder recorder =
        new(new FakeTimeProvider(Now), NullLogger<WorkflowStartRefusalRecorder>.Instance);

    public WorkflowStartRefusalRecorderTests()
    {
        world.Journal.OpenRunAsync(Arg.Do<WorkflowExecutionLog>(rows.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        world.Journal.SaveRunDetailsAsync(
                Arg.Any<Guid>(), true,
                Arg.Do<IReadOnlyList<WorkflowExecutionLogEntry>>(entries.AddRange),
                Arg.Any<IReadOnlyList<WorkflowExecutionStep>>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task A_version_that_does_not_compile_leaves_an_ended_row_with_one_entry_per_diagnostic()
    {
        var calleeId = Guid.NewGuid();
        var calleeVersionId = Guid.NewGuid();

        var refusal = await recorder.DoesNotCompileAsync(
            world.Scope, command, rootVersionId, calleeId, calleeVersionId,
            [new CompilationDiagnostic("rule-a", "First.", "a", null), new CompilationDiagnostic("rule-b", "Second.", "b", null)]);

        refusal.WorkflowId.Should().Be(calleeId);
        refusal.WorkflowVersionId.Should().Be(calleeVersionId);
        var row = Row(WorkflowFailureReasons.DidNotCompile, refusal.Message);
        entries.Should().AllSatisfy(entry => entry.ExecutionLogId.Should().Be(row.Id));
        entries.Select(entry => entry.Message).Should().Equal("rule-a: First.", "rule-b: Second.");
    }

    [Fact]
    public async Task A_compile_that_could_not_be_answered_leaves_an_ended_row()
    {
        var fault = new InvalidOperationException("secret detail");

        var refusal = await recorder.UnansweredAsync(
            world.Scope, command, rootVersionId, command.WorkflowId, rootVersionId, fault);

        refusal.InnerException.Should().BeSameAs(fault);
        Row(WorkflowFailureReasons.CompilationUnanswered, refusal.Message);
        entries.Should().ContainSingle().Which.Message.Should().NotContain("secret detail");
    }

    [Fact]
    public async Task Findings_leave_an_ended_row_and_name_the_judged_version()
    {
        var judged = Guid.NewGuid();

        var refusal = await recorder.FindingsAsync(
            world.Scope, command, rootVersionId, WorkflowFailureReasons.NodeValidationRefused, judged,
            [new WorkflowValidationFinding("helper-changed", "A helper changed type.")]);

        refusal.WorkflowId.Should().Be(command.WorkflowId);
        refusal.WorkflowVersionId.Should().Be(judged);
        Row(WorkflowFailureReasons.NodeValidationRefused, refusal.Message);
        entries.Should().ContainSingle().Which.DataJson.Should().Contain(judged.ToString());
    }

    [Fact]
    public async Task A_refusal_already_thrown_is_recorded_as_it_is()
    {
        var thrown = new WorkflowStartFindingsException(
            command.WorkflowId, rootVersionId, WorkflowFailureReasons.StartArgumentsInvalid,
            [new WorkflowValidationFinding("argument-bad", "Bad argument.")]);

        var refusal = await recorder.FindingsAsync(world.Scope, command, rootVersionId, thrown);

        refusal.Should().BeSameAs(thrown);
        Row(WorkflowFailureReasons.StartArgumentsInvalid, thrown.Message);
        entries.Should().ContainSingle();
    }

    [Fact]
    public async Task A_journal_that_fails_leaves_the_refusal_standing()
    {
        world.Journal.OpenRunAsync(Arg.Any<WorkflowExecutionLog>(), Arg.Any<CancellationToken>())
            .Throws(new InvalidOperationException("the database is away"));

        var refusal = await recorder.DoesNotCompileAsync(
            world.Scope, command, rootVersionId, command.WorkflowId, rootVersionId,
            [new CompilationDiagnostic("rule-a", "First.", null, null)]);

        refusal.Should().NotBeNull();
    }

    [Fact]
    public async Task A_triggered_start_that_ends_at_start_is_audited_and_leaves_no_row()
    {
        var workflow = world.Add(Guid.NewGuid());

        var refusal = await recorder.RefusedAtStartAsync(world.Scope, command, workflow, EndsAtStart());

        refusal.Code.Should().Be(MachineKernelRules.RunEndsAtStart);
        refusal.WorkflowId.Should().Be(command.WorkflowId);
        await world.Audit.Received(1).WriteAsync(
            new WorkflowAuditEvent(
                ReeveWorkflowAuditSink.RefusedAtStart, null, workflow.Id,
                new WorkflowAdmissionAuditData(
                    workflow.Mode, workflow.MaxConcurrentRuns, workflow.MaxQueuedRuns, workflow.OverflowBehavior.ToString(),
                    WorkflowAdmissionOutcomes.Errored, MachineKernelRules.RunEndsAtStart)),
            Arg.Any<CancellationToken>());
        rows.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_start_no_trigger_made_is_not_audited(bool calledByAnotherRun)
    {
        var workflow = world.Add(Guid.NewGuid());
        var asked = new WorkflowStartCommand(workflow.Id)
        {
            ParentExecutionId = calledByAnotherRun ? Guid.NewGuid() : null,
        };

        var refusal = await recorder.RefusedAtStartAsync(world.Scope, asked, workflow, EndsAtStart());

        refusal.Code.Should().Be(MachineKernelRules.RunEndsAtStart);
        await world.Audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task An_audit_that_fails_leaves_the_refusal_standing()
    {
        var workflow = world.Add(Guid.NewGuid());
        world.Audit.WriteAsync(Arg.Any<WorkflowAuditEvent>(), Arg.Any<CancellationToken>())
            .Throws(new InvalidOperationException("the database is away"));

        var refusal = await recorder.RefusedAtStartAsync(world.Scope, command, workflow, EndsAtStart());

        refusal.Code.Should().Be(MachineKernelRules.RunEndsAtStart);
    }

    private static MachineKernelException EndsAtStart() => new(MachineKernelRules.RunEndsAtStart, "events");

    private WorkflowExecutionLog Row(string reason, string message)
    {
        var row = rows.Should().ContainSingle().Which;
        row.Should().BeEquivalentTo(
            new
            {
                command.Fire!.AutomationId,
                command.Fire.TriggerId,
                command.WorkflowId,
                WorkflowVersionId = rootVersionId,
                Status = WorkflowExecutionStatus.Failed,
                FailureReason = reason,
                ErrorMessage = message,
                StartedAtUtc = Now,
                CompletedAtUtc = (DateTimeOffset?)Now,
            });
        return row;
    }
}
