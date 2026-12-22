#pragma warning disable RWMACHINE001

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed partial class WorkflowStarts(
    IBackendCluster cluster,
    IReplicaIdentity replica,
    IOptions<WorkflowOptions> options,
    IWorkflowRunScopeFactory scopes,
    WorkflowStartGuards guards,
    WorkflowStartCompiler compiler,
    WorkflowStartAdmitter admitter,
    ILogger<WorkflowStarts> logger) : IWorkflowStarts
{
    public async Task<WorkflowStartResult> StartAsync(WorkflowStartCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var grain = cluster.Grains.GetGrain<IWorkflowGrain>(command.WorkflowId);
        switch (await grain.Open(FireOf(command)))
        {
            case WorkflowStartOpening.Opened:
                break;
            case WorkflowStartOpening.DuplicateFire:
                LogDuplicateFire(logger, command.WorkflowId, WorkflowFireKey.Fingerprint(command.Fire!.DedupKey!));
                return new WorkflowStartResult.NotStarted(WorkflowAdmissionOutcomes.Dropped, "fire_dedup");
            case var opening:
                throw new InvalidOperationException($"Unknown workflow start opening {opening}.");
        }

        RefuseTooDeep(command);
        var (executionId, mode) = await StoreRunAsync(command, cancellationToken);
        return await AnswerAsync(grain, command.WorkflowId, executionId, mode);
    }

    private Grains.WorkflowFire? FireOf(WorkflowStartCommand command) =>
        command.Fire?.DedupKey is { } key
            ? new Grains.WorkflowFire(
                key,
                TimeSpan.FromSeconds(options.Value.Engine.FireDedupWindowSeconds),
                FireDedupKey.IsPayloadNamed(key) ? replica.ReplicaId : null)
            : null;

    private void RefuseTooDeep(WorkflowStartCommand command)
    {
        var depth = command.StartChain.Count;
        if (depth <= WorkflowRunAdmission.MaxWorkflowCallDepth)
        {
            return;
        }

        LogTooDeep(logger, command.WorkflowId, depth, WorkflowRunAdmission.MaxWorkflowCallDepth);
        throw new WorkflowCallDepthExceededException(command.WorkflowId, depth, WorkflowRunAdmission.MaxWorkflowCallDepth);
    }

    private async Task<(Guid ExecutionId, WorkflowMode Mode)> StoreRunAsync(
        WorkflowStartCommand command, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var tree = await WorkflowStartTree.ReadAsync(scope, command.WorkflowId, cancellationToken);
        await guards.AskHostAsync(command, tree.Root.Version.Id, cancellationToken);
        await guards.RequireScriptingAsync(scope, tree, cancellationToken);
        var compilation = await compiler.CompileAsync(scope, command, tree, cancellationToken);
        var executionId = await admitter.AdmitAsync(scope, command, compilation, cancellationToken);
        return (executionId, tree.Root.Workflow.Mode);
    }

    private static async Task<WorkflowStartResult> AnswerAsync(
        IWorkflowGrain grain, Guid workflowId, Guid executionId, WorkflowMode mode)
    {
        WorkflowStartAnswer answer;
        try
        {
            answer = await grain.Admit(executionId);
        }
        catch (Exception fault)
        {
            throw WorkflowStartUnansweredException.AdmitFailed(workflowId, executionId, fault);
        }

        return answer switch
        {
            WorkflowStartAnswer.Started => new WorkflowStartResult.Started(executionId),
            WorkflowStartAnswer.Queued => new WorkflowStartResult.Queued(executionId),
            WorkflowStartAnswer.RestartPending => new WorkflowStartResult.RestartPending(executionId),
            WorkflowStartAnswer.Cancelled => new WorkflowStartResult.Cancelled(executionId),
            WorkflowStartAnswer.Refused { Outcome: WorkflowAdmissionOutcomes.Errored } refused =>
                throw new WorkflowConcurrencyException(
                    workflowId, mode.ToString(), refused.Outcome,
                    WorkflowRefusals.Rejected(workflowId, mode.ToString(), refused.Reason)),
            WorkflowStartAnswer.Refused refused => new WorkflowStartResult.NotStarted(refused.Outcome, refused.Reason),
            WorkflowStartAnswer.Missing => throw WorkflowStartUnansweredException.RunGone(workflowId, executionId),
            _ => throw new InvalidOperationException($"Unknown workflow start answer {answer}."),
        };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Workflow {WorkflowId} fire {Fingerprint} collapsed by fire dedup.")]
    private static partial void LogDuplicateFire(ILogger logger, Guid workflowId, string fingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId} refused at call depth {CallDepth}, past the limit of {Limit}.")]
    private static partial void LogTooDeep(ILogger logger, Guid workflowId, int callDepth, int limit);
}
