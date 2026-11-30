using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class TriggerDataSecretSinksTests
{
    private static readonly string TriggerId = Guid.NewGuid().ToString("D");

    private static readonly string[] Secrets = ["TOP-SECRET", "NESTED-SECRET", "DEEP-SECRET", "ARRAY-SECRET"];

    private static Dictionary<string, object?> FirePayload() => new()
    {
        ["token"] = "TOP-SECRET",
        ["auth"] = new Dictionary<string, object?> { ["user"] = "bob", ["password"] = "NESTED-SECRET" },
        ["outer"] = new Dictionary<string, object?>
        {
            ["middle"] = new Dictionary<string, object?>
            {
                ["inner"] = new Dictionary<string, object?> { ["X-Api-Key"] = "DEEP-SECRET", ["label"] = "kept" }
            }
        },
        ["list"] = new object[] { new Dictionary<string, object?> { ["apiKey"] = "ARRAY-SECRET", ["n"] = 1 } },
    };

    [Fact]
    public async Task No_secret_in_a_trigger_payload_reaches_any_sink_of_the_resumed_run()
    {
        var dbName = nameof(No_secret_in_a_trigger_payload_reaches_any_sink_of_the_resumed_run);
        var db = TestDbContextFactory.Create(dbName);
        var services = new ServiceCollection();
        services.AddScoped<ReeveDbContext>(_ => TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false));
        services.AddWorkflowContextOver(db.Database.GetConnectionString()!);
        services.AddScoped<IAuditWriter>(_ => Substitute.For<IAuditWriter>());
        services.AddLogging();
        services.AddScoped<IWorkflowAuditSink, ReeveWorkflowAuditSink>();
        services.AddScoped(_ => Substitute.For<IWorkflowAuthorization>());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "wf-in", blockTypeId = "WorkflowInput" },
                new
                {
                    id = "waiter",
                    blockTypeId = "WaitForTrigger",
                    configuration = new Dictionary<string, object?> { ["TriggerIds"] = TriggerId, ["TimeoutSeconds"] = 600 }
                },
                new
                {
                    id = "reader",
                    blockTypeId = "reader-block",
                    configuration = new Dictionary<string, object?>
                    {
                        ["Whole"] = "expr:jsonPathText(${previous.waiter.TriggerData}, \"$\", \"String\")"
                    }
                },
                new { id = "wf-out", blockTypeId = "WorkflowOutput" }
            },
            edges = new object[]
            {
                new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "waiter" },
                new
                {
                    id = "c2", sourceNodeId = "waiter", targetNodeId = "reader",
                    mappings = new Dictionary<string, object>
                    {
                        ["Wired"] = new
                        {
                            type = "direct", sourceOutputName = "TriggerData",
                            projection = new { path = "$", mode = "jsonText" }
                        }
                    }
                },
                new
                {
                    id = "c3", sourceNodeId = "reader", targetNodeId = "wf-out",
                    mappings = new[] { new { sourceOutput = "Echo", targetInput = "payload" } }
                },
                new
                {
                    id = "c4", sourceNodeId = "waiter", targetNodeId = "wf-out",
                    mappings = new Dictionary<string, object>
                    {
                        ["triggerData"] = new
                        {
                            type = "direct", sourceOutputName = "TriggerData",
                            projection = new { path = "$", mode = "jsonText" }
                        }
                    }
                }
            }
        });
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "TriggerDataSecrets", null, definition, null,
            """[{"name":"payload","type":"String?"},{"name":"triggerData","type":"String?"}]""", true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        await db.SeedWaitableTriggerAsync(workflow.Id, userId, Guid.Parse(TriggerId));

        var readerInputs = new List<IReadOnlyDictionary<string, object?>>();
        var reader = Substitute.For<IWorkflowBlockPlugin>();
        reader.ExecuteAsync(
                Arg.Do<IReadOnlyDictionary<string, object?>>(readerInputs.Add),
                Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(call => new Dictionary<string, object?>
            {
                ["Echo"] = call.Arg<IReadOnlyDictionary<string, object?>>()["Wired"]
            });
        var readerFactory = Substitute.For<IWorkflowBlockFactory>();
        readerFactory.BlockTypeId.Returns("reader-block");
        readerFactory.DisplayName.Returns("Reader");
        readerFactory.Create().Returns(reader);
        readerFactory.Inputs.Returns([TextPort("Whole"), TextPort("Wired")]);
        readerFactory.Outputs.Returns([TextPort("Echo")]);

        var options = Options.Create(new WorkflowOptions
        {
            TraceMode = WorkflowTraceMode.Full,
            Engine = new WorkflowEngineOptions { ReplicaId = "replica-secret-sinks" }
        });
        var states = new WorkflowExecutionStateStore(scopeFactory, Substitute.For<ILogger<WorkflowExecutionStateStore>>());
        var suspensions = new WorkflowSuspensionService(
            scopeFactory, TestDomainMetrics.Create(), NullLogger<WorkflowSuspensionService>.Instance);
        var registry = new WorkflowBlockRegistry([new WaitForTriggerBlockFactory(), readerFactory], []);
        var hub = Substitute.For<Reeve.Application.Automations.IWorkflowExecutionNotifier>();
        var engine = TestWorkflowEngine.Create(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), hub, options,
            runState: states, suspensionService: suspensions);
        var resumer = TestWorkflowEngine.Resumer(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), hub, options,
            runState: states, suspensionService: suspensions, coordinators: engine.Coordinators);
        var store = new ReeveWorkflow.EntityFrameworkCore.EfWorkflowSuspensionResumeStore(scopeFactory, Reeve.Infrastructure.Automations.ReeveExpressionNamespaces.All);
        var waker = new WorkflowSuspensionWaker(
            store, resumer, NullLogger.Instance,
            TestWorkflowEngine.Compiler(scopeFactory, registry), new WorkflowSuspensionWakeOptions
            {
                Kinds = [WorkflowSuspensionKind.WaitForTrigger],
                PollInterval = TimeSpan.FromMinutes(5),
                ExpressionNamespaces = [ReeveExpressionNamespaces.Trigger],
                NamespaceScopeFactory = scopeFactory,
            },
            helperResolver: null, scopes: new ReeveWorkflow.EntityFrameworkCore.EfWorkflowRunScopeFactory(scopeFactory));
        var source = new ReeveWorkflowWakeSource(store, NullLogger<ReeveWorkflowWakeSource>.Instance);

        await engine.ExecuteAsync(workflow.Id, fire: null, inputParameters: null);

        var bounded = TriggerPayloadBounds.Apply(FirePayload(), out var dropped, out _);
        dropped.Should().BeEmpty();
        var wakes = new List<WorkflowSuspensionWake>();
        using (source.Subscribe((wake, _) =>
               {
                   wakes.Add(wake);
                   return Task.CompletedTask;
               }))
        {
            (await source.WakeAndNameRunsWaitingForAsync(
                    TriggerId, TriggerSyncRunner.BuildTriggerWakeData(Guid.NewGuid(), bounded, DateTimeOffset.UtcNow, 4096),
                    CancellationToken.None)).Count
                .Should().Be(1);
        }

        var moved = false;
        var givenUpAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (!moved && DateTimeOffset.UtcNow < givenUpAt)
        {
            moved = await waker.WakeNowAsync(wakes.Single(), CancellationToken.None);
            if (!moved)
                await Task.Delay(250);
        }

        moved.Should().BeTrue();
        db.ClearBoth();
        var log = await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
            .SingleAsync(entry => entry.WorkflowId == workflow.Id);
        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded, log.ErrorMessage);
        var steps = await db.WorkflowStore().WorkflowExecutionSteps.AsNoTracking()
            .Where(step => step.ExecutionLogId == log.Id).ToListAsync();
        var parked = await db.WorkflowStore().WorkflowSuspensions.AsNoTracking()
            .SingleAsync(row => row.WorkflowId == workflow.Id);

        var sinks = new Dictionary<string, string>
        {
            ["step trace"] = string.Join("\n", steps.Select(step => step.InputsJson + step.OutputsJson)),
            ["live run view"] = string.Join("\n", hub.ReceivedCalls().SelectMany(call => call.GetArguments())
                .OfType<IReadOnlyDictionary<string, object?>>().Select(argument => JsonSerializer.Serialize(argument))),
            ["run outputs"] = log.OutputsJson ?? string.Empty,
            ["block downstream"] = string.Join("\n", readerInputs.Select(inputs => JsonSerializer.Serialize(inputs))),
            ["resume record"] = parked.OutcomeJson ?? string.Empty,
        };

        foreach (var (sink, text) in sinks)
        {
            text.Should().Contain("bob", "the payload reached the {0}, so what it lacks is the masking's doing", sink);
            foreach (var secret in Secrets)
                text.Should().NotContain(secret, "the {0} is read by a person", sink);
        }

        readerInputs.Should().ContainSingle();
        readerInputs[0]["Whole"].Should().BeOfType<string>().Which.Should().Contain("\"password\":\"***\"");
    }

    private static BlockPortDefinition TextPort(string name) => new(name, name, PortValueType.OfDeclaration("String?"), false);
}
