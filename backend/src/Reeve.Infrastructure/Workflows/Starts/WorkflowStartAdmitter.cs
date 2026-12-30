using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed record WorkflowAdmittedRun(MachineRunAdmission Admission, MachineProgram Program);

internal sealed class WorkflowStartAdmitter(
    WorkflowStartGuards guards,
    WorkflowStartRefusalRecorder recorder,
    MachineLeafRunner runner,
    IWorkflowBlocks blocks,
    WorkflowGraphExecutorOptions executorOptions,
    IOptions<WorkflowOptions> options,
    TimeProvider time,
    ILogger<WorkflowStartAdmitter> logger)
{
    public async Task<WorkflowAdmittedRun> AdmitAsync(
        IWorkflowRunScope scope, WorkflowStartCommand command, WorkflowStartCompilation compilation,
        CancellationToken cancellationToken)
    {
        var root = compilation.Programs[0].Source;
        var start = StartOf(command, root.Workflow);
        await AdmitArgumentsAsync(scope, command, compilation, start, cancellationToken);
        await ValidateNodesAsync(scope, command, compilation, cancellationToken);
        var (program, policy, step) = await StartedAsync(scope, command, compilation, start, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var admission = AdmissionOf(command, step, program, policy, new MachineRunColumns(
                root.Workflow.CreatedByUserId, command.Fire?.AutomationId, command.Kind, options.Value.TraceMode,
                command.RecordLogEntries));
            return new WorkflowAdmittedRun(admission, program);
        }
        catch (MachineKernelException refusal) when (refusal.Code == MachineKernelRules.RunEndsAtStart)
        {
            throw await recorder.RefusedAtStartAsync(scope, command, root.Workflow, refusal);
        }
    }

    private static MachineRunAdmission AdmissionOf(
        WorkflowStartCommand command, MachineStep step, MachineProgram program, MachineBlockPolicy policy, MachineRunColumns columns)
    {
        if (command.DebugSessionId is null
            && MachineRunAdmissions.Of(step, program, policy, columns) is var admission
            && WorkflowRunGrantMark.Carries(admission.Image))
        {
            return admission;
        }

        return MachineRunAdmissions.Of(step, columns);
    }

    private MachineRunStart StartOf(WorkflowStartCommand command, Workflow workflow) => new(
        command.DebugSessionId ?? Guid.NewGuid(),
        workflow.CreatedByUserId,
        command.Arguments,
        command.Fire?.TriggerId,
        EnvelopeOf(command.Fire),
        command.StartChain,
        workflow.ExecutionTimeoutSeconds,
        WorkflowRunAttempt.ParseRetryPolicy(workflow.RetryPolicyJson, WorkflowGraphHelpers.JsonOptions, logger));

    private TriggerEnvelope? EnvelopeOf(ReeveWorkflow.Abstractions.WorkflowFire? fire) => fire switch
    {
        { TriggerId: not null } or { Payload.Count: > 0 } =>
            new TriggerEnvelope(fire.FiredAtUtc ?? time.GetUtcNow(), fire.Payload),
        _ => null,
    };

    private async Task AdmitArgumentsAsync(
        IWorkflowRunScope scope, WorkflowStartCommand command, WorkflowStartCompilation compilation, MachineRunStart start,
        CancellationToken cancellationToken)
    {
        var versionId = compilation.Programs[0].Source.Version.Id;
        try
        {
            await MachineStartAdmission.AdmitArgumentsAsync(
                runner, compilation.Root, start, command.RequestFor(versionId), scope.Services, cancellationToken);
        }
        catch (WorkflowStartFindingsException refusal)
        {
            await recorder.FindingsAsync(scope, command, versionId, refusal);
            throw;
        }
    }

    private async Task ValidateNodesAsync(
        IWorkflowRunScope scope, WorkflowStartCommand command, WorkflowStartCompilation compilation,
        CancellationToken cancellationToken)
    {
        foreach (var (source, callee) in compilation.Programs)
        {
            var findings = await guards.ValidateNodesAsync(
                command.WorkflowId, source.Version, callee.Program, cancellationToken);
            if (findings.Count > 0)
            {
                throw await recorder.FindingsAsync(
                    scope, command, compilation.Programs[0].Source.Version.Id,
                    WorkflowFailureReasons.NodeValidationRefused, source.Version.Id, findings);
            }
        }
    }

    private async Task<(MachineProgram Program, MachineBlockPolicy Policy, MachineStep Step)> StartedAsync(
        IWorkflowRunScope scope, WorkflowStartCommand command, WorkflowStartCompilation compilation, MachineRunStart start,
        CancellationToken cancellationToken)
    {
        var gate = new WorkflowLinkGate(guards, command, start.ExecutionId);
        try
        {
            var linked = await MachineLinker.LinkStartAsync(
                compilation.Root, gate, new MachineLinkStartChecks(blocks, executorOptions, time.GetUtcNow()),
                cancellationToken);
            var policy = runner.PolicyFor(linked.Program);
            return (linked.Program, policy, MachineCore.Start(linked, policy, start, time.GetUtcNow()));
        }
        catch (MachineLinkException) when (gate.Refusal is { } refusal)
        {
            throw refusal;
        }
        catch (MachineLinkException refusal)
        {
            throw await RefusedAsync(scope, command, compilation, WorkflowStartFindings.From(refusal));
        }
        catch (MachineLoweringException refusal)
        {
            throw await RefusedAsync(scope, command, compilation, WorkflowStartFindings.From(refusal));
        }
        catch (MachineStepException refusal)
        {
            throw await RefusedAsync(scope, command, compilation, WorkflowStartFindings.From(refusal));
        }
    }

    private Task<WorkflowStartFindingsException> RefusedAsync(
        IWorkflowRunScope scope, WorkflowStartCommand command, WorkflowStartCompilation compilation,
        WorkflowValidationFinding finding)
    {
        var versionId = compilation.Programs[0].Source.Version.Id;
        return recorder.FindingsAsync(
            scope, command, versionId, WorkflowFailureReasons.NodeValidationRefused, versionId, [finding]);
    }
}
