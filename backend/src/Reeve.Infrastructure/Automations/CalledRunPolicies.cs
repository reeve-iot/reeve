#pragma warning disable RWMACHINE001
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Automations;

internal static class CalledRunPolicies
{
    public static async Task<IReadOnlyList<MachineCalleeRunPolicyRefusal>> FindAsync(
        WorkflowDbContext db, Guid callerId, WorkflowDefinition definition, CancellationToken cancellationToken)
    {
        var called = SubWorkflowReferences.Read(definition);
        if (called.Count == 0)
            return [];

        var callees = await db.Workflows.AsNoTracking()
            .Where(workflow => called.Contains(workflow.Id)
                && db.Workflows.Any(caller => caller.Id == callerId && caller.CreatedByUserId == workflow.CreatedByUserId))
            .Select(workflow => new { workflow.Id, workflow.Name, workflow.ExecutionTimeoutSeconds, workflow.RetryPolicyJson })
            .ToDictionaryAsync(workflow => workflow.Id, cancellationToken).ConfigureAwait(false);
        var policies = callees.ToDictionary(
            callee => callee.Key,
            callee => new MachineCalleeRunPolicy(callee.Value.ExecutionTimeoutSeconds, callee.Value.RetryPolicyJson));
        return [.. MachineCalleeRunPolicies.Find(callerId, definition, policies).Select(refusal => refusal with
        {
            Message = MessageFor(callees[refusal.CalleeWorkflowId].Name, refusal.Site.NodeId),
        })];
    }

    private static string MessageFor(string callee, string callNode) =>
        $"Node '{callNode}' calls the workflow '{callee}', and a called workflow may not have an execution timeout or a retry policy "
        + $"of more than one attempt. Remove the setting from '{callee}', or set 'timeoutSeconds', 'retryCount' and 'retryEnabled' "
        + "on the call node instead.";

    public static async Task<IReadOnlySet<Guid>> CurrentCalleesAsync(WorkflowDbContext db, Guid workflowId, CancellationToken cancellationToken) =>
        SubWorkflowReferences.Read(await db.Workflows.AsNoTracking()
            .Where(workflow => workflow.Id == workflowId)
            .Select(workflow => workflow.CurrentVersion!.DefinitionJson)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false));
}
