using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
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
public sealed class WaitForTriggerLargePayloadTests
{
    private static readonly string TriggerId = Guid.NewGuid().ToString("D");

    private const int Sections = 12;

    private static string Body(int section) => new((char)('a' + section), 900);

    private static Dictionary<string, object?> FirePayload() =>
        Enumerable.Range(0, Sections).ToDictionary(
            section => $"section{section}",
            section => (object?)new Dictionary<string, object?>
            {
                ["body"] = Body(section),
                ["meta"] = new Dictionary<string, object?> { ["n"] = section },
            });

    [Fact]
    public async Task A_wait_woken_by_a_payload_of_several_kilobytes_takes_the_wake_branch_with_the_payload_whole()
    {
        var h = await Harness.StartAsync(
            nameof(A_wait_woken_by_a_payload_of_several_kilobytes_takes_the_wake_branch_with_the_payload_whole),
            timeoutSeconds: 600);

        var moved = false;
        var givenUpAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (!moved && DateTimeOffset.UtcNow < givenUpAt)
        {
            moved = await h.Waker.WakeNowAsync(h.Wake, CancellationToken.None);
            if (!moved)
                await Task.Delay(250);
        }

        h.Db.ClearBoth();
        moved.Should().BeTrue("the wake was taken; the waker said: {0}", string.Join(" || ", h.Warnings.Distinct()));
        var log = await h.Db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
            .SingleAsync(entry => entry.WorkflowId == h.WorkflowId);
        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded, log.ErrorMessage);
        log.OutputsJson.Should().Contain("satisfied");

        h.ReaderInputs.Should().ContainSingle();
        var handed = h.ReaderInputs[0]["Wired"].Should().BeOfType<string>().Subject;
        for (var section = 0; section < Sections; section++)
            handed.Should().Contain(Body(section), "section {0} reached the block whole", section);
    }

    private sealed record Harness(
        ReeveDbContext Db,
        Guid WorkflowId,
        WorkflowSuspensionWaker Waker,
        WorkflowSuspensionWake Wake,
        List<IReadOnlyDictionary<string, object?>> ReaderInputs,
        List<string> Warnings)
    {
        public static async Task<Harness> StartAsync(string dbName, int timeoutSeconds)
        {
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
                        configuration = new Dictionary<string, object?>
                        {
                            ["TriggerIds"] = TriggerId, ["TimeoutSeconds"] = timeoutSeconds
                        }
                    },
                    new { id = "reader", blockTypeId = "reader-block" },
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
                    new { id = "c3", sourceNodeId = "reader", targetNodeId = "wf-out" },
                    new
                    {
                        id = "c4", sourceNodeId = "waiter", targetNodeId = "wf-out",
                        mappings = new[] { new { sourceOutput = "Outcome", targetInput = "outcome" } }
                    }
                }
            });
            var workflow = SeededWorkflow.New(Guid.NewGuid(), "LargeWakePayload", null, definition, null,
                """[{"name":"outcome","type":"String"}]""", true, userId, DateTimeOffset.UtcNow);
            await db.SeedWorkflowAsync(workflow);
            await db.SeedWaitableTriggerAsync(workflow.Id, userId, Guid.Parse(TriggerId));

            var readerInputs = new List<IReadOnlyDictionary<string, object?>>();
            var reader = Substitute.For<IWorkflowBlockPlugin>();
            reader.ExecuteAsync(
                    Arg.Do<IReadOnlyDictionary<string, object?>>(readerInputs.Add),
                    Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, object?>());
            var readerFactory = Substitute.For<IWorkflowBlockFactory>();
            readerFactory.BlockTypeId.Returns("reader-block");
            readerFactory.DisplayName.Returns("Reader");
            readerFactory.Create().Returns(reader);
            readerFactory.Inputs.Returns([new BlockPortDefinition("Wired", "Wired", PortValueType.OfDeclaration("String?"), false)]);
            readerFactory.Outputs.Returns([]);

            var options = Options.Create(new WorkflowOptions
            {
                TraceMode = WorkflowTraceMode.Full,
                Engine = new WorkflowEngineOptions { ReplicaId = "replica-large-wake" }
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
            var warnings = new List<string>();
            var waker = new WorkflowSuspensionWaker(
                store, resumer, new WarningLog(warnings),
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
            var wakeData = TriggerSyncRunner.BuildTriggerWakeData(
                Guid.NewGuid(), bounded, DateTimeOffset.UtcNow, WorkflowOptions.DefaultMaxPayloadValueBytes);
            JsonSerializer.Serialize(wakeData).Length.Should().BeGreaterThan(10_000, "the probe is a payload larger than 10 000 characters");
            var wakes = new List<WorkflowSuspensionWake>();
            using (source.Subscribe((wake, _) =>
                   {
                       wakes.Add(wake);
                       return Task.CompletedTask;
                   }))
            {
                (await source.WakeAndNameRunsWaitingForAsync(TriggerId, wakeData, CancellationToken.None)).Count.Should().Be(1);
            }

            return new Harness(db, workflow.Id, waker, wakes.Single(), readerInputs, warnings);
        }
    }

    private sealed class WarningLog(List<string> sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            lock (sink)
                sink.Add($"{formatter(state, exception)} [{exception?.GetBaseException().Message}]");
        }
    }
}
