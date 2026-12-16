using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Xunit;
using IWorkflowAuditSink = ReeveWorkflow.Core.Hosting.IWorkflowAuditSink;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowAuditTransitionSeamTests : IDisposable
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly IServiceScope _scope = Substitute.For<IServiceScope>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();
    private readonly ReeveDbContext _db;

    public WorkflowAuditTransitionSeamTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new ReeveDbContext(options);
        _scopeFactory.CreateScope().Returns(_scope);
        _scope.ServiceProvider.Returns(_serviceProvider);
        WorkflowContextForTests.ServedBy(_serviceProvider, _db);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_deployment_that_audits_transitions_reaches_the_sink_it_was_given()
    {
        var seen = new List<ReeveWorkflow.Core.Hosting.WorkflowAuditEvent>();
        var sink = Substitute.For<IWorkflowAuditSink>();
        sink.WriteAsync(
                Arg.Do<ReeveWorkflow.Core.Hosting.WorkflowAuditEvent>(seen.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await RunAsync(auditTransitions: true, sink);

        var audited = seen.Should().ContainSingle("the run entered one block").Subject;
        audited.Kind.Should().Be(ReeveWorkflow.Core.Hosting.WorkflowAuditEventKinds.ExecutionTransitioned);
        JsonSerializer.Serialize(audited.Data).Should().Contain("node1");
    }

    [Fact]
    public async Task A_deployment_that_does_not_audit_transitions_leaves_the_sink_alone()
    {
        var sink = Substitute.For<IWorkflowAuditSink>();

        await RunAsync(auditTransitions: false, sink);

        await sink.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    private async Task RunAsync(bool auditTransitions, IWorkflowAuditSink sink)
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);
        var workflow = OneBlockWorkflow(userId);
        await SeedWorkflowAsync(workflow);

        var plugin = Substitute.For<IWorkflowBlockPlugin>();
        plugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(),
                Arg.Any<CancellationToken>())
            .Returns((IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>());

        var factory = Substitute.For<IWorkflowBlockFactory>();
        factory.BlockTypeId.Returns("noop");
        factory.DisplayName.Returns("Noop");
        factory.Create().Returns(plugin);

        var runState = Substitute.For<ReeveWorkflow.Core.Hosting.IWorkflowRunStateStore>();
        runState.TransitionAsync(Arg.Any<ReeveWorkflow.Core.Hosting.WorkflowRunStateTransition>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var engine = TestWorkflowEngine.Create(
            _scopeFactory, new WorkflowBlockRegistry([factory], [], true), _loggerFactory, TestDomainMetrics.Create(),
            _notifier,
            Options.Create(new WorkflowOptions
            {
                Engine = new Reeve.Infrastructure.Configuration.WorkflowEngineOptions
                {
                    AuditTransitions = auditTransitions
                }
            }),
            runState: runState,
            auditSink: sink);

        await engine.ExecuteAsync(workflow.Id, null, null);
    }

    private static Workflow OneBlockWorkflow(Guid userId) => SeededWorkflow.New(
        Guid.NewGuid(), "Audited", null,
        JsonSerializer.Serialize(new
        {
            nodes = new[]
            {
                (object)new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                new { id = "node1", blockTypeId = "noop", configuration = new { retryEnabled = false } }
            },
            edges = new[]
            {
                new
                {
                    id = "c0",
                    sourceNodeId = "__workflow_input__",
                    targetNodeId = "node1",
                    mappings = Array.Empty<object>()
                }
            }
        }), null, null, true, userId, DateTimeOffset.UtcNow);

    private void SeedUser(Guid userId)
    {
        if (_db.Users.Any(u => u.Id == userId)) return;
        _db.Users.Add(new User(userId, $"user_{userId:N}", "Test User", null, UserStatus.Active, false));
        _db.SaveChanges();
    }

    private async Task SeedWorkflowAsync(Workflow workflow)
    {
        var version = new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, 1, workflow.SeededDefinition(),
            workflow.SeededInputParameters(), workflow.SeededOutputParameters(),
            workflow.CreatedByUserId, workflow.CreatedAtUtc, isPublished: true, publishedAtUtc: workflow.CreatedAtUtc);

        _db.WorkflowStore().Workflows.Add(workflow);
        await _db.SaveBothAsync();

        workflow.SetCurrentVersion(version, workflow.CreatedAtUtc);
        _db.WorkflowStore().WorkflowVersions.Add(version);
        await _db.SaveBothAsync();
    }
}
