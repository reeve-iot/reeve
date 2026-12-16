using System.Text.Json;
using Reeve.Infrastructure.Configuration.Managed;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowDeleteAuditTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_deleted_workflows_deleter_is_found_from_the_audit_committed_with_the_delete()
    {
        var dbName = $"{nameof(A_deleted_workflows_deleter_is_found_from_the_audit_committed_with_the_delete)}-{Guid.NewGuid():N}";
        await using var db = TestDbContextFactory.Create(dbName);
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        db.SeedUser(alice);
        db.SeedUser(bob);
        var aliceWorkflow = await SeedWorkflowAsync(db, alice, "Alice's");
        var bobWorkflow = await SeedWorkflowAsync(db, bob, "Bob's");
        var service = ServiceOver(db);
        var audit = AuditOver(dbName);

        await service.DeleteWorkflowAsync(alice, aliceWorkflow);
        await service.DeleteWorkflowAsync(bob, bobWorkflow);

        (await audit.FindDeleterAsync(aliceWorkflow, CancellationToken.None)).Should().Be(alice);
        (await audit.FindDeleterAsync(bobWorkflow, CancellationToken.None)).Should().Be(bob);
        (await audit.FindDeleterAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeNull("no delete named that workflow");
    }

    [Fact]
    public async Task A_refused_delete_leaves_neither_an_audit_nor_a_missing_workflow()
    {
        var dbName = $"{nameof(A_refused_delete_leaves_neither_an_audit_nor_a_missing_workflow)}-{Guid.NewGuid():N}";
        await using var db = TestDbContextFactory.Create(dbName);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflowId = await SeedWorkflowAsync(db, userId, "Running");
        db.WorkflowStore().WorkflowExecutionStates.Add(new WorkflowExecutionState(
            Guid.NewGuid(), workflowId, 1, WorkflowExecutionStateStatus.Running.ToString(),
            "{}", triggerSource: "manual", ownedByReplicaId: null, startedAtUtc: Now));
        await db.SaveBothAsync();
        var service = ServiceOver(db);

        var delete = () => service.DeleteWorkflowAsync(userId, workflowId);

        await delete.Should().ThrowAsync<WorkflowHasActiveExecutionsException>();
        await using var read = TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false);
        (await read.WorkflowStore().Workflows.AnyAsync(w => w.Id == workflowId)).Should().BeTrue();
        (await AuditOver(dbName).FindDeleterAsync(workflowId, CancellationToken.None)).Should().BeNull();
        (await read.AuditEntries.AnyAsync(e => e.EventType == "workflow.deleted")).Should().BeFalse();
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

    [Fact]
    public async Task Each_cancelled_run_gets_one_row_naming_the_deleter()
    {
        var dbName = $"{nameof(Each_cancelled_run_gets_one_row_naming_the_deleter)}-{Guid.NewGuid():N}";
        var deleter = Guid.NewGuid();
        await using (var seed = TestDbContextFactory.Create(dbName))
        {
            seed.SeedUser(deleter);
        }

        var workflowId = Guid.NewGuid();
        var runs = new[] { Guid.NewGuid(), Guid.NewGuid() };

        await AuditOver(dbName).WriteCancelledRunsAsync(workflowId, deleter, runs);

        await using var read = TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false);
        var rows = await read.AuditEntries.AsNoTracking()
            .Where(e => e.EventType == "automation.run.cancelled_by_delete").ToListAsync();
        rows.Should().HaveCount(2).And.OnlyContain(row => row.UserId == deleter);
        var written = rows.Select(row =>
        {
            using var doc = JsonDocument.Parse(row.MetadataJson!);
            var root = doc.RootElement;
            root.GetProperty("workflowId").GetGuid().Should().Be(workflowId);
            root.GetProperty("deletedByUserId").GetGuid().Should().Be(deleter);
            root.GetProperty("reason").GetString().Should().Be("workflow_deleted_during_execution");
            root.TryGetProperty("cancelledAtUtc", out _).Should().BeTrue();
            return root.GetProperty("runId").GetGuid();
        });
        written.Should().BeEquivalentTo(runs);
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
        return new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blocks, clock), WorkflowContextForTests.CatalogOver(db, blocks), clock, blocks, new TriggerPluginRegistry([], []), Substitute.For<IAuditWriter>(), Substitute.For<IDeviceModelRevalidator>(), Substitute.For<IDeviceModelAlerts>(), new WorkflowDefinitionSecrets(blocks, null), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);
    }

    private static WorkflowDeleteAudit AuditOver(string dbName)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(_ =>
        {
            var scopeDb = TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false);
            var scope = Substitute.For<IServiceScope>();
            var provider = Substitute.For<IServiceProvider>();
            scope.ServiceProvider.Returns(provider);
            WorkflowContextForTests.ServedBy(provider, scopeDb);
            provider.GetService(typeof(IAuditWriter)).Returns(
                new AuditWriter(scopeDb, clock, NullLogger<AuditWriter>.Instance));
            scope.When(s => s.Dispose()).Do(_ => scopeDb.Dispose());
            return scope;
        });
        return new WorkflowDeleteAudit(scopes, NullLogger.Instance);
    }
}
