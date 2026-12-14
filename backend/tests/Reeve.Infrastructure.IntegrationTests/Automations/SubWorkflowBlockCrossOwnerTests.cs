using AwesomeAssertions;
using Reeve.Infrastructure.Configuration.Managed;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using Reeve.Tests.Shared;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class SubWorkflowBlockCrossOwnerTests
{
    [Fact]
    public async Task ExecuteAsync_runs_a_child_that_belongs_to_the_running_workflows_owner()
    {
        using var db = TestDbContextFactory.Create(nameof(ExecuteAsync_runs_a_child_that_belongs_to_the_running_workflows_owner));
        var owner = SeedUser(db);
        var child = SeedWorkflow(db, owner, "Child");
        await db.SaveBothAsync();

        var engine = Substitute.For<IWorkflowEngine>();
        await new AuthorizingSubWorkflowBlock().ExecuteAsync(Inputs(child), Context(db, engine, owner), CancellationToken.None);

        await engine.Received(1).ExecuteAsync(child, Arg.Any<ReeveWorkflow.Abstractions.WorkflowFire?>(),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_refuses_a_child_that_belongs_to_a_different_user()
    {
        using var db = TestDbContextFactory.Create(nameof(ExecuteAsync_refuses_a_child_that_belongs_to_a_different_user));
        var caller = SeedUser(db);
        var stranger = SeedUser(db);
        var strangersWorkflow = SeedWorkflow(db, stranger, "Stranger's");
        await db.SaveBothAsync();

        var engine = Substitute.For<IWorkflowEngine>();
        var act = () => new AuthorizingSubWorkflowBlock().ExecuteAsync(
            Inputs(strangersWorkflow), Context(db, engine, caller), CancellationToken.None);

        await act.Should().ThrowAsync<WorkflowNotFoundException>(
            "a workflow the running owner cannot open is indistinguishable from one that does not exist");
        await engine.DidNotReceive().ExecuteAsync(Arg.Any<Guid>(), Arg.Any<ReeveWorkflow.Abstractions.WorkflowFire?>(),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    private static Guid SeedUser(ReeveDbContext db)
    {
        var id = Guid.NewGuid();
        db.SeedUser(id);
        return id;
    }

    private static Guid SeedWorkflow(ReeveDbContext db, Guid ownerUserId, string name)
    {
        var id = Guid.NewGuid();
        db.SeedWorkflow(SeededWorkflow.New(id, name, null, SeededWorkflow.StartOnly, null, null, true, ownerUserId, DateTimeOffset.UtcNow));
        return id;
    }

    private static Dictionary<string, object?> Inputs(Guid workflowId) =>
        new() { ["WorkflowId"] = workflowId.ToString() };

    private static WorkflowBlockContext Context(ReeveDbContext db, IWorkflowEngine engine, Guid runningWorkflowOwner)
    {
        var services = Substitute.For<IServiceProvider>();
        var blocks = new WorkflowBlockRegistry([], []);
        services.GetService(typeof(IWorkflowEngine)).Returns(engine);
        services.GetService(typeof(Reeve.Infrastructure.Automations.IWorkflowEnabledGate)).Returns(TestWorkflowEnabledGate.AllEnabled);
        services.GetService(typeof(IWorkflowService)).Returns(new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blocks), WorkflowContextForTests.CatalogOver(db, blocks), new TestClock(DateTimeOffset.UtcNow), blocks, new TriggerPluginRegistry([], []), NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), modelRevalidator: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All));

        return new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = runningWorkflowOwner,
            Logger = NullLogger.Instance,
            Services = services,
        };
    }
}
