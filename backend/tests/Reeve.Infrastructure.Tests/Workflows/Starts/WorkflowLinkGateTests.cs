#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Workflows.Starts;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Tests.Workflows.Starts;

public sealed class WorkflowLinkGateTests
{
    private readonly IWorkflowStartAdmission admission = Substitute.For<IWorkflowStartAdmission>();
    private readonly WorkflowStartCommand command = new(Guid.NewGuid()) { StartChain = [Guid.NewGuid()] };
    private readonly Guid executionId = Guid.NewGuid();
    private readonly WorkflowLinkGate gate;

    public WorkflowLinkGateTests()
    {
        var guards = new WorkflowStartGuards(
            admission, Substitute.For<IWorkflowNodeValidator>(), Substitute.For<IWorkflowBlocks>(),
            NullLogger<WorkflowStartGuards>.Instance);
        gate = new WorkflowLinkGate(guards, command, executionId);
    }

    [Fact]
    public async Task A_callee_is_asked_about_as_a_call_one_level_below_the_run()
    {
        admission.DecideAsync(Arg.Any<WorkflowStartRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<WorkflowStartDecision>(WorkflowStartDecision.Admit));
        var request = await Callee();

        var verdict = await gate.DecideAsync(request, CancellationToken.None);

        verdict.Should().Be(MachineLinkVerdict.Allowed);
        gate.Refusal.Should().BeNull();
        await admission.Received(1).DecideAsync(
            new WorkflowStartRequest(request.CalleeWorkflowId, request.CalleeVersionId, WorkflowStartKind.SubWorkflow)
            {
                ParentExecutionId = executionId,
                CallDepth = 2,
            },
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_hosts_code_survives_a_refused_callee()
    {
        admission.DecideAsync(Arg.Any<WorkflowStartRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<WorkflowStartDecision>(
                WorkflowStartDecision.Refuse("workflow-disabled", "The workflow is disabled.")));
        var request = await Callee();

        var verdict = await gate.DecideAsync(request, CancellationToken.None);

        verdict.Should().Be(MachineLinkVerdict.Refused("The workflow is disabled."));
        gate.Refusal!.Code.Should().Be("workflow-disabled");
        gate.Refusal.WorkflowId.Should().Be(request.CalleeWorkflowId);
    }

    [Fact]
    public async Task A_host_fault_about_a_callee_is_kept_with_what_was_thrown()
    {
        var fault = new InvalidOperationException("boom");
        admission.DecideAsync(Arg.Any<WorkflowStartRequest>(), Arg.Any<CancellationToken>()).Throws(fault);

        var verdict = await gate.DecideAsync(await Callee(), CancellationToken.None);

        verdict.Should().BeOfType<MachineLinkVerdict.RefusedVerdict>();
        gate.Refusal!.IsFault.Should().BeTrue();
        gate.Refusal.InnerException.Should().BeSameAs(fault);
    }

    private static async Task<MachineLinkGateRequest> Callee()
    {
        var compiled = await ReeveMachineWorlds.CompileAsync(MachineGraphs.Chain());
        return new MachineLinkGateRequest(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            compiled.Program, []);
    }
}
