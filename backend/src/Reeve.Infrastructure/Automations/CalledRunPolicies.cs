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
            Message = MessageFor(callees[refusal.CalleeWorkflowId].Name, CallerOf(definition, refusal.Site)),
        })];
    }

    private static string CallerOf(WorkflowDefinition definition, MachineNodePath site)
    {
        var canvas = definition;
        var node = canvas.Nodes.First(candidate => candidate.Id == site.Segments[0].NodeId);
        foreach (var segment in site.Segments.Skip(1))
        {
            canvas = node.SubCanvases![segment.Branch!];
            node = canvas.Nodes.First(candidate => candidate.Id == segment.NodeId);
        }

        return node.DisplayName is { Length: > 0 } name ? $"{name} ({node.Id})" : $"Node '{node.Id}'";
    }

    private static string MessageFor(string callee, string callNode) =>
        $"{callNode} calls the workflow '{callee}', and a called workflow may not have an execution timeout or a retry policy "
        + $"of more than one attempt. Remove the setting from '{callee}', or set 'timeoutSeconds', 'retryCount' and 'retryEnabled' "
        + "on the call node instead.";

    public static async Task<IReadOnlySet<Guid>> CurrentCalleesAsync(WorkflowDbContext db, Guid workflowId, CancellationToken cancellationToken) =>
        SubWorkflowReferences.Read(await db.Workflows.AsNoTracking()
            .Where(workflow => workflow.Id == workflowId)
            .Select(workflow => workflow.CurrentVersion!.DefinitionJson)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false));
}
