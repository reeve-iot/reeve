#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Workflows.Starts;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Workflows.Starts;

public sealed class WorkflowStartGuardsTests
{
    private const string Unanswered = "Whether this workflow may start could not be answered.";

    private readonly IWorkflowStartAdmission admission = Substitute.For<IWorkflowStartAdmission>();
    private readonly IWorkflowNodeValidator validator = Substitute.For<IWorkflowNodeValidator>();
    private readonly IWorkflowBlocks blocks = Substitute.For<IWorkflowBlocks>();
    private readonly WorkflowStartCommand command = new(Guid.NewGuid());
    private readonly WorkflowStartGuards guards;

    public WorkflowStartGuardsTests() =>
        guards = new WorkflowStartGuards(admission, validator, blocks, NullLogger<WorkflowStartGuards>.Instance);

    [Fact]
    public async Task An_admitted_start_goes_on()
    {
        Answer(WorkflowStartDecision.Admit);

        await guards.AskHostAsync(command, Guid.NewGuid(), CancellationToken.None);
    }

    [Fact]
    public async Task A_refusal_carries_the_hosts_code_and_message()
    {
        Answer(WorkflowStartDecision.Refuse("workflow-disabled", "The workflow is disabled."));

        var ask = () => guards.AskHostAsync(command, Guid.NewGuid(), CancellationToken.None);

        var refusal = (await ask.Should().ThrowExactlyAsync<WorkflowStartRefusedException>()
            .WithMessage("The workflow is disabled.")).Which;
        refusal.Code.Should().Be("workflow-disabled");
        refusal.WorkflowId.Should().Be(command.WorkflowId);
        refusal.IsFault.Should().BeFalse();
    }

    [Fact]
    public async Task A_host_that_throws_refuses_the_start_as_a_fault()
    {
        var fault = new InvalidOperationException("the database is away");
        admission.DecideAsync(Arg.Any<WorkflowStartRequest>(), Arg.Any<CancellationToken>()).Throws(fault);

        var ask = () => guards.AskHostAsync(command, Guid.NewGuid(), CancellationToken.None);

        var refusal = (await ask.Should().ThrowExactlyAsync<WorkflowStartRefusedException>().WithMessage(Unanswered)).Which;
        refusal.IsFault.Should().BeTrue();
        refusal.InnerException.Should().BeSameAs(fault);
    }

    [Fact]
    public async Task A_host_that_answers_nothing_refuses_the_start_as_a_fault()
    {
        Answer(null!);

        var ask = () => guards.AskHostAsync(command, Guid.NewGuid(), CancellationToken.None);

        (await ask.Should().ThrowExactlyAsync<WorkflowStartRefusedException>().WithMessage(Unanswered))
            .Which.IsFault.Should().BeTrue();
    }

    [Fact]
    public async Task The_callers_cancellation_is_not_a_fault_of_the_host()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        admission.DecideAsync(Arg.Any<WorkflowStartRequest>(), Arg.Any<CancellationToken>())
            .Throws(new OperationCanceledException(cancelled.Token));

        var ask = () => guards.AskHostAsync(command, Guid.NewGuid(), cancelled.Token);

        await ask.Should().ThrowExactlyAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Scripting_is_asked_for_each_workflow_with_its_own_owner()
    {
        var world = new StartScope();
        var root = Version(world, Guid.NewGuid());
        var callee = Version(world, Guid.NewGuid());
        Privileged();
        world.Authorization.HasCapabilityAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);

        await guards.RequireScriptingAsync(world.Scope, Tree(root, callee), CancellationToken.None);

        await world.Authorization.Received(1).HasCapabilityAsync(
            root.Workflow.CreatedByUserId, WorkflowCapabilities.Scripting, Arg.Any<CancellationToken>());
        await world.Authorization.Received(1).HasCapabilityAsync(
            callee.Workflow.CreatedByUserId, WorkflowCapabilities.Scripting, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_callee_whose_owner_may_not_script_refuses_the_start_and_is_audited()
    {
        var world = new StartScope();
        var root = Version(world, Guid.NewGuid());
        var callee = Version(world, Guid.NewGuid());
        Privileged();
        world.Authorization.HasCapabilityAsync(root.Workflow.CreatedByUserId, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var require = () => guards.RequireScriptingAsync(world.Scope, Tree(root, callee), CancellationToken.None);

        await require.Should().ThrowExactlyAsync<WorkflowScriptingPermissionException>();
        await world.Audit.Received(1).WriteAsync(
            Arg.Is<WorkflowAuditEvent>(e => e.SubjectId == callee.Workflow.Id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_node_validators_findings_are_answered()
    {
        var (version, program) = await Compiled();
        var finding = new WorkflowValidationFinding("helper-changed", "A helper changed type.");
        validator.ValidateAsync(Arg.Any<WorkflowNodeValidationRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<IReadOnlyList<WorkflowValidationFinding>>([finding]));

        var findings = await guards.ValidateNodesAsync(command.WorkflowId, version, program, CancellationToken.None);

        findings.Should().Equal(finding);
        await validator.Received(1).ValidateAsync(
            Arg.Is<WorkflowNodeValidationRequest>(r => r.VersionId == version.Id && r.Phase == WorkflowValidationPhase.Admission),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_node_validator_that_throws_refuses_the_start_as_a_fault()
    {
        var (version, program) = await Compiled();
        validator.ValidateAsync(Arg.Any<WorkflowNodeValidationRequest>(), Arg.Any<CancellationToken>())
            .Throws(new InvalidOperationException("boom"));

        var validate = () => guards.ValidateNodesAsync(command.WorkflowId, version, program, CancellationToken.None);

        (await validate.Should().ThrowExactlyAsync<WorkflowStartRefusedException>().WithMessage(Unanswered))
            .Which.IsFault.Should().BeTrue();
    }

    private static async Task<(WorkflowVersion Version, ReeveWorkflow.Core.Compilation.WorkflowProgram Program)> Compiled()
    {
        var graph = MachineGraphs.Chain();
        var compiled = await ReeveMachineWorlds.CompileAsync(graph);
        var version = new WorkflowVersion(
            Guid.NewGuid(), compiled.WorkflowId, 1, graph.ToJson(), null, null, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        return (version, compiled.Program);
    }

    private static WorkflowStartVersion Version(StartScope world, Guid owner)
    {
        var workflow = world.Add(owner);
        return new WorkflowStartVersion(workflow, workflow.CurrentVersion!);
    }

    private static WorkflowStartTree Tree(WorkflowStartVersion root, params WorkflowStartVersion[] callees) =>
        new(root, callees, new Dictionary<Guid, Guid>());

    private void Privileged() =>
        blocks.ContainsPrivilegedBlock(Arg.Any<IReadOnlySet<string>>()).Returns(true);

    private void Answer(WorkflowStartDecision decision) =>
        admission.DecideAsync(Arg.Any<WorkflowStartRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<WorkflowStartDecision>(decision));
}
