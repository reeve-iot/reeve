using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.PluginAbstractions.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowRunScopeTests
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly IServiceScope _scope = Substitute.For<IServiceScope>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();

    public WorkflowRunScopeTests()
    {
        _scopeFactory.CreateScope().Returns(_scope);
        _scope.ServiceProvider.Returns(_serviceProvider);
    }

    private async Task<(WorkflowRunPin? Pin, WorkflowRunObservation? Observation)> RunAndCaptureInsideAsync(
        string dbName, Func<Task> run)
    {
        var db = TestDbContextFactory.Create(dbName);
        WorkflowContextForTests.ServedBy(_serviceProvider, db);
        _serviceProvider.GetService(typeof(IAuditWriter)).Returns(Substitute.For<IAuditWriter>());

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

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
        await db.SeedWorkflowAsync(workflow);

        WorkflowRunPin? seenPin = null;
        WorkflowRunObservation? seenObservation = null;
        var plugin = Substitute.For<IWorkflowBlockPlugin>();
        plugin.ExecuteAsync(
                Arg.Any<IReadOnlyDictionary<string, object?>>(),
                Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                seenPin = WorkflowRunPinScope.Consume();
                seenObservation = WorkflowRunObservationScope.Consume();
                return (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>();
            });

        var factory = Substitute.For<IWorkflowBlockFactory>();
        factory.BlockTypeId.Returns("probe-block");
        factory.DisplayName.Returns("Probe");
        factory.Create().Returns(plugin);

        var engine = TestWorkflowEngine.Create(
            _scopeFactory, new WorkflowBlockRegistry([factory], [], true), _loggerFactory,
            TestDomainMetrics.Create(), _notifier,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        WorkflowId = workflow.Id;
        CurrentVersionId = (await db.WorkflowStore().WorkflowVersions
            .FirstAsync(v => v.WorkflowId == workflow.Id)).Id;
        Engine = engine;
        await run();
        return (seenPin, seenObservation);
    }

    private Guid WorkflowId { get; set; }
    private Guid CurrentVersionId { get; set; }
    private WorkflowEngine Engine { get; set; } = null!;

    [Fact]
    public async Task Nothing_inside_a_run_inherits_the_pin_or_the_debug_session_that_started_it()
    {
        var (pin, observation) = await RunAndCaptureInsideAsync(
            nameof(Nothing_inside_a_run_inherits_the_pin_or_the_debug_session_that_started_it),
            async () =>
            {
                using var pinScope = WorkflowRunPinScope.Push(new WorkflowRunPin { VersionId = CurrentVersionId });
                using var observationScope = WorkflowRunObservationScope.Push(
                    new WorkflowRunObservation { RecordLogEntries = true, DebugSessionId = Guid.NewGuid() });
                await Engine.ExecuteAsync(WorkflowId, null, null);
            });

        pin.Should().BeNull("a nested run inheriting the parent's version would run the wrong definition");
        observation.Should().BeNull("a nested run inheriting the debug session would bind two runs to one session");
    }

    [Fact]
    public async Task A_second_run_started_from_one_push_gets_nothing()
    {
        WorkflowRunObservation? first = null, second = null;
        var (_, _) = await RunAndCaptureInsideAsync(
            nameof(A_second_run_started_from_one_push_gets_nothing),
            async () =>
            {
                using var observationScope = WorkflowRunObservationScope.Push(
                    new WorkflowRunObservation { RecordLogEntries = true });
                first = WorkflowRunObservationScope.Consume();
                second = WorkflowRunObservationScope.Consume();
                await Engine.ExecuteAsync(WorkflowId, null, null);
            });

        first.Should().NotBeNull();
        second.Should().BeNull("the first read took it");
    }

    [Fact]
    public void Disposing_a_push_restores_the_value_it_replaced()
    {
        var outer = new WorkflowRunPin { VersionId = Guid.NewGuid() };
        using (WorkflowRunPinScope.Push(outer))
        {
            using (WorkflowRunPinScope.Push(new WorkflowRunPin { VersionId = Guid.NewGuid() }))
            {
            }

            WorkflowRunPinScope.Consume().Should().BeSameAs(outer,
                "an inner scope closing must give the outer one back, not clear it");
        }
    }
}
