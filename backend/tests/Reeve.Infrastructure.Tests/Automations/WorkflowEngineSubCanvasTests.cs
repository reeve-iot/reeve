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
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowEngineSubCanvasTests : IDisposable
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly IServiceScope _scope = Substitute.For<IServiceScope>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();
    private readonly ReeveDbContext _db;

    public WorkflowEngineSubCanvasTests()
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

    private WorkflowEngine CreateEngine(WorkflowBlockRegistry registry) =>
        TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier,
            Options.Create(new WorkflowOptions()));

    private sealed class InnerBlock : IWorkflowBlockPlugin
    {
        public IReadOnlyDictionary<string, object?>? SeenInputs { get; private set; }

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken ct)
        {
            SeenInputs = inputs;
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?> { ["innerOut"] = "executed-in-branch" });
        }
    }

    private sealed class InnerFactory(InnerBlock plugin) : IWorkflowBlockFactory
    {
        public string BlockTypeId => "inner-block";
        public string DisplayName => "Inner Block";
        public string Description => "Test inner block";
        public string Category => "Test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [Text("Seed")];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [Text("innerOut")];
        public IWorkflowBlockPlugin Create() => plugin;
    }

    private sealed class ControlPlugin(string subCanvasName, bool callSubCanvas = true) : IWorkflowBlockPlugin
    {
        public bool SawExecutor { get; private set; }

        public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken ct)
        {
            SawExecutor = context.SubCanvasExecutor is not null;
            if (!callSubCanvas || context.SubCanvasExecutor is null)
                return new Dictionary<string, object?> { ["SubResult"] = null };

            var sub = await context.SubCanvasExecutor.ExecuteAsync(subCanvasName, inputs, ct);
            return new Dictionary<string, object?>
            {
                ["SubResult"] = sub.TryGetValue("innerOut", out var v) ? v : null
            };
        }
    }

    private sealed class ControlFactory(ControlPlugin plugin, IReadOnlyCollection<string> names) : IWorkflowBlockFactory
    {
        public string BlockTypeId => "control-block";
        public string DisplayName => "Control Block";
        public string Description => "Test control block";
        public string Category => "Test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("SubResult", "SubResult", PortValueType.Of("String?"), false)];
        public IReadOnlyCollection<string> SubCanvasNames => names;
        public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasInputs(string subCanvasName) =>
            names.Contains(subCanvasName) ? [Text("Seed")] : [];
        public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasOutputs(string subCanvasName) =>
            names.Contains(subCanvasName) ? [Text("innerOut")] : [];
        public IWorkflowBlockPlugin Create() => plugin;
    }

    private static Dictionary<string, object> Direct(string source, string target) =>
        new() { [target] = new { type = "direct", sourceOutputName = source } };

    private static BlockPortDefinition Text(string name) => new(name, name, PortValueType.String, false);

    private const string FinalOutput = """[{"name":"final","type":"String?"}]""";

    private static object InnerCanvas() => new
    {
        nodes = new object[]
        {
            new { id = "innerNode", blockTypeId = "inner-block" },
            new { id = "innerOutput", blockTypeId = "WorkflowOutput" }
        },
        edges = new object[]
        {
            new
            {
                id = "innerConn",
                sourceNodeId = "innerNode",
                targetNodeId = "innerOutput",
                mappings = Direct("innerOut", "innerOut")
            }
        }
    };

    private static object InnerCanvasWithInput() => new
    {
        nodes = new object[]
        {
            new { id = "innerInput", blockTypeId = "WorkflowInput" },
            new { id = "innerNode", blockTypeId = "inner-block" },
            new { id = "innerOutput", blockTypeId = "WorkflowOutput" }
        },
        edges = new object[]
        {
            new
            {
                id = "seedConn",
                sourceNodeId = "innerInput",
                targetNodeId = "innerNode",
                mappings = Direct("Seed", "Seed")
            },
            new
            {
                id = "innerConn",
                sourceNodeId = "innerNode",
                targetNodeId = "innerOutput",
                mappings = Direct("innerOut", "innerOut")
            }
        }
    };

    private static Workflow ParentWorkflowCarryingSeed(Guid userId) =>
        SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "start", blockTypeId = "WorkflowInput" },
                    new
                    {
                        id = "controlNode",
                        blockTypeId = "control-block",
                        configuration = new { Seed = "from-parent" },
                        subCanvases = new Dictionary<string, object> { ["Branch"] = InnerCanvasWithInput() }
                    },
                    new { id = "final", blockTypeId = "WorkflowOutput" }
                },
                edges = new object[]
                {
                    new { id = "c_start", sourceNodeId = "start", targetNodeId = "controlNode" },
                    new { id = "c_out", sourceNodeId = "controlNode", targetNodeId = "final", mappings = Direct("SubResult", "final") }
                }
            }), null, FinalOutput, true, userId, DateTimeOffset.UtcNow);

    private static Workflow ParentWorkflow(Guid userId, bool declareSubCanvas)
    {
        var control = declareSubCanvas
            ? (object)new
            {
                id = "controlNode",
                blockTypeId = "control-block",
                subCanvases = new Dictionary<string, object> { ["Branch"] = InnerCanvas() }
            }
            : new { id = "controlNode", blockTypeId = "control-block" };

        return SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "start", blockTypeId = "WorkflowInput" }, control,
                    new { id = "final", blockTypeId = "WorkflowOutput" }
                },
                edges = new object[]
                {
                    new { id = "c_start", sourceNodeId = "start", targetNodeId = "controlNode" },
                    new { id = "c_out", sourceNodeId = "controlNode", targetNodeId = "final", mappings = Direct("SubResult", "final") }
                }
            }), null, FinalOutput, true, userId, DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task ExecuteAsync_runs_the_sub_canvas_and_projects_its_output_onto_the_parent()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);
        var workflow = ParentWorkflow(userId, declareSubCanvas: true);
        await SeedWorkflowAsync(workflow);

        var inner = new InnerBlock();
        var control = new ControlPlugin("Branch");
        var registry = new WorkflowBlockRegistry([new ControlFactory(control, ["Branch"]), new InnerFactory(inner)], [], true);

        var result = await CreateEngine(registry).ExecuteAsync(workflow.Id, null, null);

        result.Should().ContainKey("final").WhoseValue.Should().Be("executed-in-branch",
            "the inner canvas's WorkflowOutput travels back through the parent block's own output map");
        inner.SeenInputs.Should().NotBeNull("the inner block ran");
    }

    [Fact]
    public async Task ExecuteAsync_refuses_a_stored_sub_canvas_its_block_does_not_declare()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);
        var workflow = ParentWorkflow(userId, declareSubCanvas: true);
        await SeedWorkflowAsync(workflow);

        var control = new ControlPlugin("Branch", callSubCanvas: false);
        var registry = new WorkflowBlockRegistry([new ControlFactory(control, []), new InnerFactory(new InnerBlock())], [], true);

        var run = async () => await CreateEngine(registry).ExecuteAsync(workflow.Id, null, null);

        (await run.Should().ThrowAsync<WorkflowDoesNotCompileException>(
                "the stored canvas is one no run of this block would ever reach"))
            .Which.Diagnostics.Should().Contain(d => d.RuleId == CompilationRules.SubCanvasNameUnknown);
        control.SawExecutor.Should().BeFalse("a refused run starts no node");
    }

    [Fact]
    public async Task ExecuteAsync_hands_the_executor_to_a_declaring_block_even_with_no_sub_canvas_stored()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);
        var workflow = ParentWorkflow(userId, declareSubCanvas: false);
        await SeedWorkflowAsync(workflow);

        var control = new ControlPlugin("Branch", callSubCanvas: false);
        var registry = new WorkflowBlockRegistry([new ControlFactory(control, ["Branch"])], [], true);

        await CreateEngine(registry).ExecuteAsync(workflow.Id, null, null);

        control.SawExecutor.Should().BeTrue(
            "declaring a name is enough; the engine does not first check that the definition stored a canvas for it");
    }

    [Fact]
    public async Task ExecuteAsync_withholds_the_executor_from_a_block_that_declares_no_sub_canvas_names()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);
        var workflow = ParentWorkflow(userId, declareSubCanvas: false);
        await SeedWorkflowAsync(workflow);

        var control = new ControlPlugin("Branch", callSubCanvas: false);
        var registry = new WorkflowBlockRegistry([new ControlFactory(control, [])], [], true);

        await CreateEngine(registry).ExecuteAsync(workflow.Id, null, null);

        control.SawExecutor.Should().BeFalse("a block that declares no sub-canvas names is handed no executor, stored branch or not");
    }

    [Fact]
    public async Task ExecuteAsync_seeds_every_inner_WorkflowInput_with_what_the_parent_passed_down()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);
        var workflow = ParentWorkflowCarryingSeed(userId);
        await SeedWorkflowAsync(workflow);

        var inner = new InnerBlock();
        var control = new ControlPlugin("Branch");
        var registry = new WorkflowBlockRegistry([new ControlFactory(control, ["Branch"]), new InnerFactory(inner)], [], true);

        await CreateEngine(registry).ExecuteAsync(workflow.Id, null, null);

        inner.SeenInputs.Should().NotBeNull("the inner block ran");
        inner.SeenInputs!.Should().ContainKey("Seed").WhoseValue.Should().Be("from-parent",
            "a sub-canvas WorkflowInput node stands for the whole input map the parent block handed down");
    }

    [Fact]
    public async Task ExecuteAsync_runs_a_declared_sub_canvas_the_definition_does_not_hold_as_the_empty_branch()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);
        var workflow = ParentWorkflow(userId, declareSubCanvas: false);
        await SeedWorkflowAsync(workflow);

        var control = new ControlPlugin("Branch");
        var registry = new WorkflowBlockRegistry([new ControlFactory(control, ["Branch"])], [], true);

        var result = await CreateEngine(registry).ExecuteAsync(workflow.Id, null, null);

        control.SawExecutor.Should().BeTrue();
        result.Should().ContainKey("final").WhoseValue.Should().BeNull(
            "the branch the editor writes for a declared name runs, and produces nothing");
    }
}
