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
using ReeveWorkflow.Core.Execution;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowFireEnvelopeTests
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly IServiceScope _scope = Substitute.For<IServiceScope>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();

    private static readonly DateTimeOffset FireInstant = new(2026, 8, 24, 23, 14, 5, TimeSpan.Zero);

    public WorkflowFireEnvelopeTests()
    {
        _scopeFactory.CreateScope().Returns(_scope);
        _scope.ServiceProvider.Returns(_serviceProvider);
    }

    [Fact]
    public async Task A_fire_reaches_the_run_row_and_the_trigger_namespace()
    {
        var db = TestDbContextFactory.Create(nameof(A_fire_reaches_the_run_row_and_the_trigger_namespace));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);
        _serviceProvider.GetService(typeof(IAuditWriter)).Returns(Substitute.For<IAuditWriter>());

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "FireEnvelope", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "wf-in", blockTypeId = "WorkflowInput" },
                    new
                    {
                        id = "notify",
                        blockTypeId = "notify-block",
                        configuration = new Dictionary<string, object?>
                        {
                            ["Message"] = "expr:jsonPath(${trigger.zone}, \"$\", \"String\")",
                            ["FiredAt"] = "expr:${trigger.firedAt}"
                        }
                    }
                },
                edges = new object[]
                {
                    new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "notify" }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var automation = new Automation(Guid.NewGuid(), "FireEnvelope", null, workflow.Id, null,
            true, false, userId, DateTimeOffset.UtcNow);
        db.Automations.Add(automation);
        var triggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(triggerId, automation.Id,
            "camera.objectDetected", "{}", true, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        IReadOnlyDictionary<string, object?>? seenInputs = null;
        var plugin = Substitute.For<IWorkflowBlockPlugin>();
        plugin.ExecuteAsync(
                Arg.Do<IReadOnlyDictionary<string, object?>>(i => seenInputs = i),
                Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?>());

        var factory = Substitute.For<IWorkflowBlockFactory>();
        factory.BlockTypeId.Returns("notify-block");
        factory.DisplayName.Returns("Notify");
        factory.Create().Returns(plugin);

        var engine = TestWorkflowEngine.Create(
            _scopeFactory, new WorkflowBlockRegistry([factory], [], true), _loggerFactory,
            TestDomainMetrics.Create(), _notifier,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        await engine.ExecuteAsync(workflow.Id,
            fire: new WorkflowFire
            {
                AutomationId = automation.Id,
                TriggerId = triggerId,
                FiredAtUtc = FireInstant,
                Payload = new Dictionary<string, object?> { ["zone"] = "driveway" },
                DedupKey = "event:cam|obs:1"
            },
            inputParameters: null);

        db.ClearBoth();
        var log = await db.WorkflowStore().WorkflowExecutionLogs.SingleAsync();
        log.AutomationId.Should().Be(automation.Id, "the fire says which automation fired");
        log.TriggerId.Should().Be(triggerId, "the fire says which trigger fired");

        seenInputs.Should().NotBeNull("the block after the input node must have run");
        seenInputs!["Message"].Should().Be("driveway");
        seenInputs["FiredAt"].Should().BeOfType<DateTimeOffset>().And.Be(FireInstant,
            "the fire carries its own instant; falling back to UtcNow would also produce a DateTimeOffset");
    }

}
