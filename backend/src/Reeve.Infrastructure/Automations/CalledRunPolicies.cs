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

        var policies = await db.Workflows.AsNoTracking()
            .Where(workflow => called.Contains(workflow.Id))
            .Select(workflow => new { workflow.Id, workflow.ExecutionTimeoutSeconds, workflow.RetryPolicyJson })
            .ToDictionaryAsync(
                workflow => workflow.Id,
                workflow => new MachineCalleeRunPolicy(workflow.ExecutionTimeoutSeconds, workflow.RetryPolicyJson),
                cancellationToken).ConfigureAwait(false);
        return MachineCalleeRunPolicies.Find(callerId, definition, policies);
    }

    public static async Task<IReadOnlySet<Guid>> CurrentCalleesAsync(WorkflowDbContext db, Guid workflowId, CancellationToken cancellationToken) =>
        SubWorkflowReferences.Read(await db.Workflows.AsNoTracking()
            .Where(workflow => workflow.Id == workflowId)
            .Select(workflow => workflow.CurrentVersion!.DefinitionJson)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false));
}
