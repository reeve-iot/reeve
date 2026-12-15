using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.IntegrationTests.Devices;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Editor;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ClusterCapture;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowEditorChangeLogHandoverTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    private static readonly Reeve.Infrastructure.Automations.WorkflowBlockRegistry NoBlocks = new([], [], true);

    private static CreateWorkflowRequest Definition(string name) =>
        new(name, null, SeededWorkflow.StartOnly, null, null, null, null, null, null, null, null, null);

    [Fact]
    public async Task An_enlisted_editor_write_is_appended_by_its_adopted_outer_committer()
    {
        var before = await world.HighestSeqAsync();
        await using var serviceScope = world.Scope();
        var services = serviceScope.ServiceProvider;
        var host = services.GetRequiredService<ReeveDbContext>();
        var workflowOptions = new DbContextOptionsBuilder<WorkflowDbContext>().UseNpgsql(host.Database.GetDbConnection());
        ((DbContextOptionsBuilder)workflowOptions).UseReeveClusterCapture(services);
        await using var workflow = new WorkflowDbContext(workflowOptions.Options);
        var seam = new ReeveWorkflowEditorTransaction(host, workflow, services.GetRequiredService<IWorkflowWriteLog>());
        var editor = WorkflowContextForTests.EditorFor(host, NoBlocks, transaction: seam, workflowContext: workflow);

        await using var outer = await host.Database.BeginTransactionAsync();
        var handover = ConfigWrite.Adopt(outer);
        var created = await editor.CreateAsync(world.UserId, Definition($"workflow handover {Guid.NewGuid():N}"));
        var handed = new RecordingChangeLog();
        await handover.AppendAsync(handed, CancellationToken.None);
        await outer.CommitAsync();

        handed.CarriesKeyless("workflow").Should().BeTrue("the enlisted scope hands its entry to the committer that adopted the transaction");
        (await world.EntriesAfterAsync(before)).Should().Contain(("workflow", created.Workflow.Id.ToString()));
    }

    [Fact]
    public async Task A_borrowed_editor_write_is_appended_by_its_adopted_outer_committer()
    {
        var before = await world.HighestSeqAsync();
        await using var serviceScope = world.Scope();
        var services = serviceScope.ServiceProvider;
        var host = services.GetRequiredService<ReeveDbContext>();
        var workflowOptions = new DbContextOptionsBuilder<WorkflowDbContext>().UseNpgsql(world.ConnectionString);
        ((DbContextOptionsBuilder)workflowOptions).UseReeveClusterCapture(services);
        await using var workflow = new WorkflowDbContext(workflowOptions.Options);
        var seam = new ReeveWorkflowEditorTransaction(host, workflow, services.GetRequiredService<IWorkflowWriteLog>());
        var editor = WorkflowContextForTests.EditorFor(host, NoBlocks, transaction: seam, workflowContext: workflow);
        await using var outer = await host.Database.BeginTransactionAsync();
        var handover = ConfigWrite.Adopt(outer);
        var created = await editor.CreateAsync(world.UserId, Definition($"workflow borrowed {Guid.NewGuid():N}"));
        var handed = new RecordingChangeLog();
        await handover.AppendAsync(handed, CancellationToken.None);
        await outer.CommitAsync();

        handed.CarriesKeyless("workflow").Should().BeTrue("the borrowed scope hands its entry to the committer that adopted the transaction");
        (await world.EntriesAfterAsync(before)).Should().Contain(("workflow", created.Workflow.Id.ToString()));
    }

    [Fact]
    public async Task An_enlisted_editor_write_refuses_an_outer_transaction_without_a_committer_handover()
    {
        var before = await world.HighestSeqAsync();
        await using var serviceScope = world.Scope();
        var services = serviceScope.ServiceProvider;
        var host = services.GetRequiredService<ReeveDbContext>();
        var workflowOptions = new DbContextOptionsBuilder<WorkflowDbContext>().UseNpgsql(host.Database.GetDbConnection());
        ((DbContextOptionsBuilder)workflowOptions).UseReeveClusterCapture(services);
        await using var workflow = new WorkflowDbContext(workflowOptions.Options);
        var seam = new ReeveWorkflowEditorTransaction(host, workflow, services.GetRequiredService<IWorkflowWriteLog>());
        var editor = WorkflowContextForTests.EditorFor(host, NoBlocks, transaction: seam, workflowContext: workflow);

        await using var outer = await host.Database.BeginTransactionAsync();
        var write = () => editor.CreateAsync(world.UserId, Definition($"unadopted workflow {Guid.NewGuid():N}"));

        await write.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("A configuration write joined a transaction whose committer does not append its change-log entries.");
        await outer.RollbackAsync();
        (await world.EntriesAfterAsync(before)).Should().BeEmpty();
    }
}
