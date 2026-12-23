using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Fires;

internal sealed class MachineFireRig : IAsyncDisposable
{
    public const string Node = "a";

    private MachineFireRig(WorkflowRunWorld world, ReeveDbContext database)
    {
        World = world;
        Database = database;
    }

    public WorkflowRunWorld World { get; }

    public ReeveDbContext Database { get; }

    public static async Task<MachineFireRig> StartAsync()
    {
        (string, string)[] nodes = [(Node, ProbeLeafBlock.TypeId)];
        var world = await WorkflowRunWorld.StartAsync(
            1, nodes, new WorkflowRunWorldSettings { StoredPrograms = true, RealWorkflowGrain = true, Callee = nodes });
        var database = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .WithApplicationServices()
            .UseNpgsql(world.Cluster.ConnectionString)
            .UseTimescaleDb()
            .Options);
        await database.SeedUserAsync(WorkflowRunWorld.Owner);
        await database.SeedUserAsync(WorkflowRunWorld.CalleeOwner);
        return new MachineFireRig(world, database);
    }

    public IAutomationRunStarts RunStarts(DroppedPayloadKeyNotes notes) => new FrontDoorAutomationRunStarts(
        World.FrontDoor(World.Cluster.Silos[0]), notes, NullLogger<FrontDoorAutomationRunStarts>.Instance);

    public async Task<AutomationTrigger> TriggerAsync(Guid workflowId, string triggerTypeId, string configurationJson)
    {
        var workflow = await Database.WorkflowStore().Workflows.AsNoTracking().SingleAsync(row => row.Id == workflowId);
        return await FireSeed.TriggerAsync(Database, workflow, triggerTypeId, configurationJson);
    }

    public async Task<IReadOnlyList<WorkflowExecutionLog>> FinishedRunsAsync(params Guid[] workflowIds)
    {
        foreach (var workflowId in workflowIds)
        {
            foreach (var run in await World.RunIdsAsync(workflowId))
            {
                await World.FinishedAsync(run);
            }
        }

        return await Database.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().ToListAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Database.DisposeAsync();
        await World.DisposeAsync();
    }
}
