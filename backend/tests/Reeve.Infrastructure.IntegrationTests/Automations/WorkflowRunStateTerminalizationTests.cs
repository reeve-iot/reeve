using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Workflows;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows;
using Reeve.PluginAbstractions.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowRunStateTerminalizationTests
{
    private static IServiceScopeFactory WireScope(string dbName)
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(_ =>
        {
            var scopedDb = TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false);
            var provider = Substitute.For<IServiceProvider>();
            WorkflowContextForTests.ServedBy(provider, scopedDb);
            provider.GetService(typeof(IAuditWriter)).Returns(Substitute.For<IAuditWriter>());

            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            scope.When(s => s.Dispose()).Do(_ => scopedDb.Dispose());
            return scope;
        });

        return scopeFactory;
    }

    private static (WorkflowEngine Engine, Guid WorkflowId, ReeveDbContext SeedDb) Build(
        string dbName, Func<IReadOnlyDictionary<string, object?>> onBlock)
    {
        var seedDb = TestDbContextFactory.Create(dbName);
        var scopeFactory = WireScope(dbName);

        var userId = Guid.NewGuid();
        seedDb.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), dbName, null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "wf-in", blockTypeId = "WorkflowInput" },
                    new { id = "probe", blockTypeId = "probe-block" }
                },
                edges = new object[] { new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "probe" } }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        seedDb.SeedWorkflowAsync(workflow).GetAwaiter().GetResult();

        var plugin = Substitute.For<IWorkflowBlockPlugin>();
        plugin.ExecuteAsync(
                Arg.Any<IReadOnlyDictionary<string, object?>>(),
                Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => onBlock());

        var factory = Substitute.For<IWorkflowBlockFactory>();
        factory.BlockTypeId.Returns("probe-block");
        factory.DisplayName.Returns("Probe");
        factory.Create().Returns(plugin);

        var stateStore = new WorkflowExecutionStateStore(
            scopeFactory, Substitute.For<ILogger<WorkflowExecutionStateStore>>());

        var engine = TestWorkflowEngine.Create(
            scopeFactory, new WorkflowBlockRegistry([factory], [], true),
            Substitute.For<ILoggerFactory>(), TestDomainMetrics.Create(),
            Substitute.For<IWorkflowExecutionNotifier>(),
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()),
            runState: stateStore);

        return (engine, workflow.Id, seedDb);
    }

    private static async Task<WorkflowExecutionState> SingleRowAsync(ReeveDbContext db, Guid workflowId)
    {
        var rows = await db.WorkflowStore().WorkflowExecutionStates.AsNoTracking()
            .Where(e => e.WorkflowId == workflowId).ToListAsync();
        rows.Should().ContainSingle("one run writes one state row");
        return rows[0];
    }

    [Fact]
    public async Task A_run_that_succeeds_closes_its_own_state_row()
    {
        var (engine, workflowId, db) = Build(
            nameof(A_run_that_succeeds_closes_its_own_state_row),
            () => new Dictionary<string, object?> { ["ok"] = true });

        await engine.ExecuteAsync(workflowId, null, null);

        var row = await SingleRowAsync(db, workflowId);
        row.Status.Should().Be(nameof(WorkflowExecutionStateStatus.Completed),
            "a row left Running is reclaimed by the next replica start and the finished run is re-entered");
        row.CompletedAtUtc.Should().NotBeNull("a closed row records when it closed");
        row.FailureReason.Should().BeNull("nothing failed");
    }

    [Fact]
    public async Task A_run_that_throws_closes_its_row_the_other_way()
    {
        var (engine, workflowId, db) = Build(
            nameof(A_run_that_throws_closes_its_row_the_other_way),
            () => throw new InvalidOperationException("probe exploded"));

        var run = async () => await engine.ExecuteAsync(workflowId, null, null);
        await run.Should().ThrowAsync<Exception>();

        var row = await SingleRowAsync(db, workflowId);
        row.Status.Should().Be(nameof(WorkflowExecutionStateStatus.Failed),
            "the two exits must not agree, or the success assertion above would hold for a failure too");
        row.CompletedAtUtc.Should().NotBeNull();
    }
}
