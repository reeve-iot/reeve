using System.Runtime.CompilerServices;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowResumeCharacterisationTests
{
    private const string CarriedValue = "carried-across-the-suspension";
    private const string InputValue = "supplied-at-the-start";

    private readonly ILoggerFactory loggerFactory = NullLoggerFactory.Instance;
    private readonly IServiceScopeFactory scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly IServiceScope scope = Substitute.For<IServiceScope>();
    private readonly IServiceProvider serviceProvider = Substitute.For<IServiceProvider>();

    public WorkflowResumeCharacterisationTests()
    {
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);
        serviceProvider.GetService(typeof(IAuditWriter)).Returns(Substitute.For<IAuditWriter>());
    }

    private const string DeclaredInputs = """[{"name":"seed","type":"String","isRequired":true}]""";

    private const string DeclaredOutputs =
        """[{"name":"carried","type":"String"},{"name":"woken","type":"String"},{"name":"supplied","type":"String"}]""";

    private static readonly Guid TriggerId = Guid.NewGuid();

    private static string DefinitionJson() => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput" },
            new { id = "source", blockTypeId = "source-block" },
            new
            {
                id = "waiter",
                blockTypeId = "WaitForTrigger",
                configuration = new Dictionary<string, object?>
                {
                    ["TriggerIds"] = TriggerId.ToString(),
                    ["TimeoutSeconds"] = 600
                }
            },
            new
            {
                id = "echo",
                blockTypeId = "echo-block",
                configuration = new Dictionary<string, object?> { ["Value"] = "expr:${parameter.seed}" }
            },
            new { id = "wo", blockTypeId = "WorkflowOutput" }
        },
        edges = new object[]
        {
            new { id = "c1", sourceNodeId = "start", targetNodeId = "source" },
            new { id = "c2", sourceNodeId = "source", targetNodeId = "waiter" },
            new { id = "c3", sourceNodeId = "waiter", targetNodeId = "echo" },
            new { id = "c4", sourceNodeId = "source", targetNodeId = "wo", mappings = new[] { new { sourceOutput = "out1", targetInput = "carried" } } },
            new { id = "c5", sourceNodeId = "waiter", targetNodeId = "wo", mappings = new[] { new { sourceOutput = "Outcome", targetInput = "woken" } } },
            new { id = "c6", sourceNodeId = "echo", targetNodeId = "wo", mappings = new[] { new { sourceOutput = "echoed", targetInput = "supplied" } } }
        }
    });

    private WorkflowEngine CreateEngine(WorkflowBlockRegistry registry) => TestWorkflowEngine.Create(
        scopeFactory, registry, loggerFactory, TestDomainMetrics.Create(), notifier,
        Options(), suspensionService: Suspensions());

    private WorkflowRunResumer CreateResumer(WorkflowBlockRegistry registry) => TestWorkflowEngine.Resumer(
        scopeFactory, registry, loggerFactory, TestDomainMetrics.Create(), notifier,
        Options(), suspensionService: Suspensions());

    private static Microsoft.Extensions.Options.IOptions<Reeve.Infrastructure.Configuration.WorkflowOptions> Options() =>
        Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions());

    private WorkflowSuspensionService Suspensions() => new(
        scopeFactory, TestDomainMetrics.Create(), NullLogger<WorkflowSuspensionService>.Instance);

    private static void Declare(IWorkflowBlockFactory factory, string[] inputs, string[] outputs)
    {
        factory.Inputs.Returns([.. inputs.Select(Port)]);
        factory.Outputs.Returns([.. outputs.Select(Port)]);
    }

    private static BlockPortDefinition Port(string name) => new(name, name, PortValueType.String, false);

    private static WorkflowBlockRegistry Registry(StrongBox<int> sourceRuns)
    {
        var sourcePlugin = Substitute.For<IWorkflowBlockPlugin>();
        sourcePlugin.ExecuteAsync(
                Arg.Any<IReadOnlyDictionary<string, object?>>(),
                Arg.Any<WorkflowBlockContext>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref sourceRuns.Value);
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(
                    new Dictionary<string, object?> { ["out1"] = CarriedValue });
            });

        var sourceFactory = Substitute.For<IWorkflowBlockFactory>();
        sourceFactory.BlockTypeId.Returns("source-block");
        sourceFactory.Create().Returns(sourcePlugin);
        Declare(sourceFactory, [], ["out1"]);

        var echoPlugin = Substitute.For<IWorkflowBlockPlugin>();
        echoPlugin.ExecuteAsync(
                Arg.Any<IReadOnlyDictionary<string, object?>>(),
                Arg.Any<WorkflowBlockContext>(),
                Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?>
                {
                    ["echoed"] = call.Arg<IReadOnlyDictionary<string, object?>>().GetValueOrDefault("Value")
                }));

        var echoFactory = Substitute.For<IWorkflowBlockFactory>();
        echoFactory.BlockTypeId.Returns("echo-block");
        echoFactory.Create().Returns(echoPlugin);
        Declare(echoFactory, ["Value"], ["echoed"]);

        return new WorkflowBlockRegistry([sourceFactory, echoFactory, new WaitForTriggerBlockFactory()], []);
    }

    [Fact]
    public async Task A_resumed_run_produces_an_output_from_a_node_that_ran_before_it_suspended()
    {
        var db = TestDbContextFactory.Create(nameof(A_resumed_run_produces_an_output_from_a_node_that_ran_before_it_suspended));
        WorkflowContextForTests.ServedBy(serviceProvider, db);

        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var workflow = SeededWorkflow.New(
            Guid.NewGuid(), "ResumeCharacterisation", null, DefinitionJson(),
            DeclaredInputs, DeclaredOutputs, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        await db.SeedWaitableTriggerAsync(workflow.Id, userId, TriggerId);

        var sourceRuns = new StrongBox<int>(0);
        var registry = Registry(sourceRuns);
        var engine = CreateEngine(registry);

        var inputs = new Dictionary<string, object?> { ["seed"] = InputValue };
        var suspendedOutputs = await engine.ExecuteAsync(workflow.Id, null, inputs);
        suspendedOutputs.Should().BeEmpty("a suspended run has produced no outputs yet");

        db.ClearBoth();
        var suspension = await db.WorkflowStore().WorkflowSuspensions
            .AsNoTracking()
            .SingleAsync(s => s.WorkflowId == workflow.Id);

        suspension.StatePayloadJson.Should().Contain("source");
        suspension.StatePayloadJson.Should().Contain(CarriedValue);

        var resumed = new ResumeContext
        {
            SuspensionId = suspension.Id,
            ExecutionLogId = suspension.ExecutionLogId,
            WorkflowId = suspension.WorkflowId,
            BlockId = suspension.BlockId,
            Kind = suspension.Kind,
            OutcomeJson = """{"outcome":"satisfied"}""",
            StatePayloadJson = suspension.StatePayloadJson,
            SuspendedAtUtc = suspension.SuspendedAtUtc
        };

        sourceRuns.Value.Should().Be(1, "the pre-suspension node ran once, before the wait");

        await CreateResumer(registry).ResumeFromSuspensionAsync(resumed, CancellationToken.None);

        db.ClearBoth();
        var log = await db.WorkflowStore().WorkflowExecutionLogs
            .AsNoTracking()
            .SingleAsync(e => e.Id == suspension.ExecutionLogId);

        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        log.OutputsJson.Should().NotBeNull();
        var outputs = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(log.OutputsJson!)!;
        outputs["carried"].GetString().Should().Be(CarriedValue);
        sourceRuns.Value.Should().Be(1,
            "the value alone cannot tell a restored output from a re-executed node — only the count can, and "
            + "re-running a node the run already paid for is the failure this whole payload exists to prevent");

        outputs["woken"].GetString().Should().Be("satisfied",
            "the wait block's own answer is what the nodes after it read, so a resume must inject it");
        outputs["supplied"].GetString().Should().Be(InputValue,
            "a node running AFTER the resume read ${parameter.seed}, so the inputs came back from the payload "
            + "rather than from a caller who is long gone");
    }

    [Fact]
    public async Task A_resumed_run_stays_on_the_version_it_started_even_after_a_newer_one_is_published()
    {
        var db = TestDbContextFactory.Create(nameof(A_resumed_run_stays_on_the_version_it_started_even_after_a_newer_one_is_published));
        WorkflowContextForTests.ServedBy(serviceProvider, db);

        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var workflow = SeededWorkflow.New(
            Guid.NewGuid(), "ResumePinning", null, DefinitionJson(),
            DeclaredInputs, DeclaredOutputs, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        await db.SeedWaitableTriggerAsync(workflow.Id, userId, TriggerId);

        var sourceRuns = new StrongBox<int>(0);
        var registry = Registry(sourceRuns);
        var engine = CreateEngine(registry);

        await engine.ExecuteAsync(workflow.Id, null, new Dictionary<string, object?> { ["seed"] = InputValue });

        db.ClearBoth();
        var suspension = await db.WorkflowStore().WorkflowSuspensions.AsNoTracking().SingleAsync(s => s.WorkflowId == workflow.Id);

        var tracked = await db.WorkflowStore().Workflows.Include(w => w.CurrentVersion).SingleAsync(w => w.Id == workflow.Id);
        var newer = new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, tracked.CurrentVersion!.VersionNumber + 1,
            SeededWorkflow.WellFormed(JsonSerializer.Serialize(new { nodes = new object[] { new { id = "start", blockTypeId = "WorkflowInput" } } })),
            null, null, userId, DateTimeOffset.UtcNow, isPublished: true);
        db.WorkflowStore().WorkflowVersions.Add(newer);
        tracked.SetCurrentVersion(newer, DateTimeOffset.UtcNow);
        await db.SaveBothAsync();
        db.ClearBoth();

        await CreateResumer(registry).ResumeFromSuspensionAsync(cancellationToken: CancellationToken.None, ctx: new ResumeContext
        {
            SuspensionId = suspension.Id,
            ExecutionLogId = suspension.ExecutionLogId,
            WorkflowId = suspension.WorkflowId,
            BlockId = suspension.BlockId,
            Kind = suspension.Kind,
            OutcomeJson = """{"outcome":"satisfied"}""",
            StatePayloadJson = suspension.StatePayloadJson,
            SuspendedAtUtc = suspension.SuspendedAtUtc
        });

        db.ClearBoth();
        var log = await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().SingleAsync(e => e.Id == suspension.ExecutionLogId);

        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        var outputs = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(log.OutputsJson!)!;
        outputs.Should().ContainKey("carried",
            "the run resumes on the version it started, so the mapping that version declared is still the one that applies");
    }
}
