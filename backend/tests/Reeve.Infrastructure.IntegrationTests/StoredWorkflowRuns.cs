using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class StoredWorkflowRuns
{
    private static readonly CompilationOptions Compilation = new()
    {
        NamespaceRegistrations = Reeve.Infrastructure.Automations.ReeveExpressionNamespaces.All,
        TypeRegistry = TestTypeRegistry.Create(),
    };

    public static async Task<MachineDriveResult> RunAsync(
        ReeveDbContext db, IWorkflowBlocks blocks, Guid workflowId, ReeveMachineWorldOptions options)
    {
        var store = db.WorkflowStore();
        var workflows = await store.Workflows.AsNoTracking().Include(w => w.CurrentVersion)
            .Where(w => w.CurrentVersion != null).ToListAsync();
        var pins = workflows.ToDictionary(w => w.Id, w => w.CurrentVersion!.Id);
        var compiler = TestWorkflowCompiler.CompilerOver(store, blocks);
        var compiled = new Dictionary<Guid, MachineCompiledWorkflow>();
        foreach (var workflow in workflows)
        {
            var program = await compiler.EnsureProgramAsync(workflow.CurrentVersion!, pins, CancellationToken.None);
            compiled[workflow.Id] = new MachineCompiledWorkflow(program.Program!, program.Verdict, workflow.Id, CanvasSignature.Empty)
            {
                OwnerId = workflow.CreatedByUserId,
                Compilation = Compilation,
            };
        }

        var linked = compiled[workflowId].WithCallees([.. compiled.Values.Where(entry => entry.WorkflowId != workflowId)]);
        var world = ReeveMachineWorlds.Build(linked, new ReeveMachineEffects(), options with { Owner = compiled[workflowId].OwnerId, Mode = ReeveWorkflow.Machine.Testing.MachineLeafMode.Awaited });
        return await new MachineReferenceDriver(world).RunAsync(cancellationToken: TestContext.Current.CancellationToken);
    }
}
