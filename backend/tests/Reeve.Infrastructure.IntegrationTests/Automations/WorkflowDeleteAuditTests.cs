using Reeve.Infrastructure.Configuration.Managed;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Machine.Kernel;
using Reeve.Infrastructure.IntegrationTests.Workflows;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowDeleteAuditTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_delete_writes_an_audit_naming_the_deleter_and_the_workflow()
    {
        var dbName = $"{nameof(A_delete_writes_an_audit_naming_the_deleter_and_the_workflow)}-{Guid.NewGuid():N}";
        await using var db = TestDbContextFactory.Create(dbName);
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        db.SeedUser(alice);
        db.SeedUser(bob);
        var aliceWorkflow = await SeedWorkflowAsync(db, alice, "Alice's");
        var bobWorkflow = await SeedWorkflowAsync(db, bob, "Bob's");
        var service = ServiceOver(db);
        await service.DeleteWorkflowAsync(alice, aliceWorkflow);
        await service.DeleteWorkflowAsync(bob, bobWorkflow);

        (await DeletersOfAsync(dbName, aliceWorkflow)).Should().Equal(alice);
        (await DeletersOfAsync(dbName, bobWorkflow)).Should().Equal(bob);
    }

    [Fact]
    public async Task A_refused_delete_leaves_neither_an_audit_nor_a_missing_workflow()
    {
        var dbName = $"{nameof(A_refused_delete_leaves_neither_an_audit_nor_a_missing_workflow)}-{Guid.NewGuid():N}";
        await using var db = TestDbContextFactory.Create(dbName);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflowId = await SeedWorkflowAsync(db, userId, "Running");
        await db.SaveBothAsync();
        await AdmitRunAsync(db, workflowId, userId);
        var service = ServiceOver(db);

        var delete = () => service.DeleteWorkflowAsync(userId, workflowId);

        await delete.Should().ThrowAsync<WorkflowHasActiveExecutionsException>();
        await using var read = TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false);
        (await read.WorkflowStore().Workflows.AnyAsync(w => w.Id == workflowId)).Should().BeTrue();
        (await DeletersOfAsync(dbName, workflowId)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_delete_audit_keeps_the_workflow()
    {
        var dbName = $"{nameof(A_failed_delete_audit_keeps_the_workflow)}-{Guid.NewGuid():N}";
        await using var db = TestDbContextFactory.Create(dbName);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflowId = await SeedWorkflowAsync(db, userId, "Kept");
        await db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE integration.audit_entries ADD CONSTRAINT refuse_workflow_deleted CHECK (\"EventType\" <> 'workflow.deleted')");
        var service = ServiceOver(db);

        var delete = () => service.DeleteWorkflowAsync(userId, workflowId);

        await delete.Should().ThrowAsync<DbUpdateException>();
        await using var read = TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false);
        (await read.WorkflowStore().Workflows.AnyAsync(workflow => workflow.Id == workflowId))
            .Should().BeTrue("the delete and its audit share one transaction");
    }

    private static async Task<IReadOnlyList<Guid?>> DeletersOfAsync(string dbName, Guid workflowId)
    {
        await using var read = TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false);
        var target = workflowId.ToString();
        var deletions = await read.AuditEntries.AsNoTracking()
            .Where(entry => entry.EventType == "workflow.deleted")
            .ToListAsync();
        return deletions.Where(entry => entry.MetadataJson!.Contains(target)).Select(entry => (Guid?)entry.UserId).ToList();
    }

    private static async Task AdmitRunAsync(ReeveDbContext db, Guid workflowId, Guid owner)
    {
        var services = new ServiceCollection();
        services.AddWorkflowContextOver(db.Database.GetConnectionString()!);
        await using var provider = services.BuildServiceProvider();
        var version = await db.WorkflowStore().WorkflowVersions
            .Where(row => row.WorkflowId == workflowId).Select(row => row.Id).SingleAsync();
        await provider.QueueAsync(new MachineRunAdmission(
            Guid.NewGuid(), workflowId, "{}"u8.ToArray(), "{}", owner, null, WorkflowStartKind.Manual,
            WorkflowTraceMode.Full, true, Now, [new MachineRunPin(workflowId, version)]));
    }

    private static async Task<Guid> SeedWorkflowAsync(ReeveDbContext db, Guid userId, string name)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), name, null, "{}", null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        return workflow.Id;
    }

    private static WorkflowService ServiceOver(ReeveDbContext db)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        var blocks = new WorkflowBlockRegistry([], [], true);
        return new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blocks, clock), WorkflowContextForTests.CatalogOver(db, blocks), clock, blocks, Substitute.For<IAuditWriter>(), Substitute.For<IDeviceModelRevalidator>(), Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), new WorkflowDefinitionSecrets(blocks, null), DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db));
    }

}
