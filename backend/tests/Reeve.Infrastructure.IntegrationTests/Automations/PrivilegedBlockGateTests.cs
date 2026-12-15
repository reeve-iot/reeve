using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class PrivilegedBlockGateTests
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly IServiceScope _scope = Substitute.For<IServiceScope>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();
    private readonly IAuthorizationService _authorization = Substitute.For<IAuthorizationService>();

    public PrivilegedBlockGateTests()
    {
        _scopeFactory.CreateScope().Returns(_scope);
        _scope.ServiceProvider.Returns(_serviceProvider);
        _serviceProvider.GetService(typeof(IAuthorizationService)).Returns(_authorization);
        _serviceProvider.GetService(typeof(IAuditWriter)).Returns(Substitute.For<IAuditWriter>());
    }

    private sealed class DangerousBlockFactory(IWorkflowBlockPlugin plugin) : IWorkflowBlockFactory
    {
        public string BlockTypeId => "danger-block";
        public string DisplayName => "Danger";
        public string Description => "A block that says running it is privileged.";
        public string Category => "Test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public bool IsPrivileged => true;
        public IWorkflowBlockPlugin Create() => plugin;
    }

    private sealed class OrdinaryBlockFactory(IWorkflowBlockPlugin plugin) : IWorkflowBlockFactory
    {
        public string BlockTypeId => "ordinary-block";
        public string DisplayName => "Ordinary";
        public string Description => "A block that says nothing about privilege.";
        public string Category => "Test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => plugin;
    }

    private async Task<(WorkflowEngine Engine, Guid WorkflowId, IWorkflowBlockPlugin Plugin)> ArrangeAsync(
        string dbName, string blockTypeId, bool ownerHasScripting, bool privileged)
    {
        var db = TestDbContextFactory.Create(dbName);
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        _authorization.GetPermissionCodesAsync(userId, Arg.Any<CancellationToken>())
            .Returns(ownerHasScripting
                ? new[] { PermissionCodes.WorkflowsScripting }
                : []);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), dbName, null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "wf-in", blockTypeId = "WorkflowInput" },
                    new { id = "n1", blockTypeId = blockTypeId }
                },
                edges = new object[] { new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "n1" } }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var plugin = Substitute.For<IWorkflowBlockPlugin>();
        plugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(),
                Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?>());

        IWorkflowBlockFactory factory = privileged
            ? new DangerousBlockFactory(plugin)
            : new OrdinaryBlockFactory(plugin);

        var engine = TestWorkflowEngine.Create(
            _scopeFactory, new WorkflowBlockRegistry([factory], [], true), _loggerFactory,
            TestDomainMetrics.Create(), _notifier,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        return (engine, workflow.Id, plugin);
    }

    [Fact]
    public async Task A_privileged_block_is_refused_when_the_owner_lacks_the_capability()
    {
        var (engine, workflowId, plugin) = await ArrangeAsync(
            nameof(A_privileged_block_is_refused_when_the_owner_lacks_the_capability),
            "danger-block", ownerHasScripting: false, privileged: true);

        var act = () => engine.ExecuteAsync(workflowId, null, null);

        await act.Should().ThrowAsync<WorkflowScriptingPermissionException>();
        await plugin.DidNotReceive().ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(),
            Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_privileged_block_runs_when_the_owner_has_the_capability()
    {
        var (engine, workflowId, plugin) = await ArrangeAsync(
            nameof(A_privileged_block_runs_when_the_owner_has_the_capability),
            "danger-block", ownerHasScripting: true, privileged: true);

        await engine.ExecuteAsync(workflowId, null, null);

        await plugin.Received(1).ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(),
            Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_ordinary_block_is_not_gated()
    {
        var (engine, workflowId, plugin) = await ArrangeAsync(
            nameof(An_ordinary_block_is_not_gated),
            "ordinary-block", ownerHasScripting: false, privileged: false);

        await engine.ExecuteAsync(workflowId, null, null);

        await plugin.Received(1).ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(),
            Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>());
    }
}
