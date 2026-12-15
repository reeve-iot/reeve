using System.Text.Json;
using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using Reeve.Tests.Shared;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowEngineTests
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly IServiceScope _scope = Substitute.For<IServiceScope>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();

    public WorkflowEngineTests()
    {
        _scopeFactory.CreateScope().Returns(_scope);
        _scope.ServiceProvider.Returns(_serviceProvider);
    }

    private static string Outputs(params (string Name, string Type)[] outputs) =>
        JsonSerializer.Serialize(outputs.Select(o => new { name = o.Name, type = o.Type }));

    private static string Params(params (string Name, string Type)[] inputs) => Outputs(inputs);

    private static void Declare(IWorkflowBlockFactory factory, string[] inputs, string[] outputs)
    {
        factory.Inputs.Returns([.. inputs.Select(Text)]);
        factory.Outputs.Returns([.. outputs.Select(Text)]);
    }

    [Fact]
    public async Task ExecuteAsync_runs_simple_workflow_successfully()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_runs_simple_workflow_successfully));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new {
                nodes = new[] {
                    new { id = "start", blockTypeId = "WorkflowInput" },
                    new { id = "node1", blockTypeId = "test-block" }
                },
                edges = new[] {
                    new { id = "c_start", sourceNodeId = "start", targetNodeId = "node1" }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var blockPlugin = Substitute.For<IWorkflowBlockPlugin>();
        blockPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["output1"] = "val1" });

        var blockFactory = Substitute.For<IWorkflowBlockFactory>();
        blockFactory.BlockTypeId.Returns("test-block");
        blockFactory.DisplayName.Returns("Test Block");
        blockFactory.Create().Returns(blockPlugin);

        var registry = new WorkflowBlockRegistry([blockFactory], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));
        using var observationScope = ReeveWorkflow.Abstractions.WorkflowRunObservationScope.Push(
            new ReeveWorkflow.Abstractions.WorkflowRunObservation { RecordLogEntries = true });
        var result = await engine.ExecuteAsync(workflow.Id, null, null);

        result.Should().BeEmpty();
        var log = db.WorkflowStore().WorkflowExecutionLogs.Single();
        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        log.WorkflowId.Should().Be(workflow.Id);

        db.WorkflowStore().WorkflowExecutionLogEntries.Should().HaveCount(2);
        await blockPlugin.Received(1).ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>());

        await _notifier.Received(1).NotifyNodeStartedAsync(workflow.Id, Arg.Any<Guid>(), "node1", Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>());
        await _notifier.Received(1).NotifyNodeCompletedAsync(workflow.Id, Arg.Any<Guid>(), "node1", Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_resolves_inputs_and_outputs_correctly()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_resolves_inputs_and_outputs_correctly));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new[] {
                    new { id = "start", blockTypeId = "WorkflowInput" },
                    new { id = "node1", blockTypeId = "source-block" },
                    new { id = "node2", blockTypeId = "target-block" },
                    new { id = "wfout", blockTypeId = "WorkflowOutput" }
                },
                edges = new object[] {
                    new { id = "c_start", sourceNodeId = "start", targetNodeId = "node1" },
                    new {
                        id = "conn1",
                        sourceNodeId = "node1",
                        targetNodeId = "node2",
                        mappings = new[] {
                            new { sourceOutput = "out1", targetInput = "in1" }
                        }
                    },
                    new { id = "c_out", sourceNodeId = "node2", targetNodeId = "wfout",
                          mappings = new[] { new { sourceOutput = "out2", targetInput = "wfOut" } } }
                }
            }), null, Outputs(("wfOut", "String")), true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var sourcePlugin = Substitute.For<IWorkflowBlockPlugin>();
        sourcePlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["out1"] = "data-from-1" });

        var targetPlugin = Substitute.For<IWorkflowBlockPlugin>();
        targetPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["out2"] = "final-result" });

        var sourceFactory = Substitute.For<IWorkflowBlockFactory>();
        sourceFactory.BlockTypeId.Returns("source-block");
        sourceFactory.Create().Returns(sourcePlugin);
        Declare(sourceFactory, [], ["out1"]);

        var targetFactory = Substitute.For<IWorkflowBlockFactory>();
        targetFactory.BlockTypeId.Returns("target-block");
        targetFactory.Create().Returns(targetPlugin);
        Declare(targetFactory, ["in1"], ["out2"]);

        var registry = new WorkflowBlockRegistry([sourceFactory, targetFactory], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));
        var result = await engine.ExecuteAsync(workflow.Id, null, null);

        result.Should().ContainKey("wfOut").WhoseValue.Should().Be("final-result");

        await targetPlugin.Received(1).ExecuteAsync(
            Arg.Is<IReadOnlyDictionary<string, object?>>(d => d["in1"] as string == "data-from-1"),
            Arg.Any<WorkflowBlockContext>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_creates_activity_span_for_each_executed_node()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_creates_activity_span_for_each_executed_node));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Tracing test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new[]
                {
                    new { id = "start", blockTypeId = "WorkflowInput" },
                    new { id = "node1", blockTypeId = "source-block" },
                    new { id = "node2", blockTypeId = "target-block" }
                },
                edges = new object[]
                {
                    new { id = "c_start", sourceNodeId = "start", targetNodeId = "node1" },
                    new
                    {
                        id = "conn1",
                        sourceNodeId = "node1",
                        targetNodeId = "node2",
                        mappings = new[]
                        {
                            new { sourceOutput = "out1", targetInput = "in1" }
                        }
                    }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var sourcePlugin = Substitute.For<IWorkflowBlockPlugin>();
        sourcePlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["out1"] = "value" });

        var targetPlugin = Substitute.For<IWorkflowBlockPlugin>();
        targetPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["out2"] = "done" });

        var sourceFactory = Substitute.For<IWorkflowBlockFactory>();
        sourceFactory.BlockTypeId.Returns("source-block");
        sourceFactory.DisplayName.Returns("Source");
        sourceFactory.Create().Returns(sourcePlugin);
        Declare(sourceFactory, [], ["out1"]);

        var targetFactory = Substitute.For<IWorkflowBlockFactory>();
        targetFactory.BlockTypeId.Returns("target-block");
        targetFactory.DisplayName.Returns("Target");
        targetFactory.Create().Returns(targetPlugin);
        Declare(targetFactory, ["in1"], ["out2"]);

        var endedActivities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == ReeveWorkflow.Core.Hosting.WorkflowTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => endedActivities.Add(activity)
        };
        ActivitySource.AddActivityListener(listener);

        var registry = new WorkflowBlockRegistry([sourceFactory, targetFactory], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));
        await engine.ExecuteAsync(workflow.Id, null, null);

        endedActivities.Select(a => a.OperationName).Should()
            .BeEquivalentTo(["workflow.execute", "workflow.block.execute", "workflow.block.execute"]);

        var blockActivities = endedActivities.Where(a => a.OperationName == "workflow.block.execute").ToList();
        blockActivities.Select(GetNodeIdTag).Should().BeEquivalentTo(["node1", "node2"]);
        blockActivities.Select(GetBlockTypeIdTag).Should().BeEquivalentTo(["source-block", "target-block"]);
    }

    [Fact]
    public async Task ExecuteAsync_handles_block_failure()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_handles_block_failure));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new[]
                {
                    new { id = "start", blockTypeId = "WorkflowInput" },
                    new { id = "node1", blockTypeId = "fail-block" }
                },
                edges = new[]
                {
                    new { id = "c_start", sourceNodeId = "start", targetNodeId = "node1" }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var blockPlugin = Substitute.For<IWorkflowBlockPlugin>();
        blockPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyDictionary<string, object?>>(new Exception("Block failed intentionally")));

        var blockFactory = Substitute.For<IWorkflowBlockFactory>();
        blockFactory.BlockTypeId.Returns("fail-block");
        blockFactory.Create().Returns(blockPlugin);

        var registry = new WorkflowBlockRegistry([blockFactory], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));
        using var observationScope = ReeveWorkflow.Abstractions.WorkflowRunObservationScope.Push(
            new ReeveWorkflow.Abstractions.WorkflowRunObservation { RecordLogEntries = true });
        Func<Task> act = () => engine.ExecuteAsync(workflow.Id, null, null);

        await act.Should().ThrowAsync<Exception>().WithMessage("Block failed intentionally");
        var log = db.WorkflowStore().WorkflowExecutionLogs.Single();
        log.Status.Should().Be(WorkflowExecutionStatus.Failed);
        log.ErrorMessage.Should().Contain("Block failed intentionally");

        await _notifier.Received(1).NotifyNodeFailedAsync(workflow.Id, Arg.Any<Guid>(), "node1", Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Is<string>(e => e.Contains("Block failed intentionally")), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    private static string? GetNodeIdTag(Activity activity) =>
        activity.Tags.FirstOrDefault(tag => tag.Key == "workflow.node.id").Value;

    private static string? GetBlockTypeIdTag(Activity activity) =>
        activity.Tags.FirstOrDefault(tag => tag.Key == "workflow.node.block_type_id").Value;

    [Fact]
    public async Task ExecuteAsync_uses_WorkflowInput_and_WorkflowOutput_nodes()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_uses_WorkflowInput_and_WorkflowOutput_nodes));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new[] {
                    new { id = "inputNode", blockTypeId = "WorkflowInput" },
                    new { id = "logicNode", blockTypeId = "logic-block" },
                    new { id = "outputNode", blockTypeId = "WorkflowOutput" }
                },
                edges = new[] {
                    new {
                        id = "conn1",
                        sourceNodeId = "inputNode",
                        targetNodeId = "logicNode",
                        mappings = new[] {
                            new { sourceOutput = "inParam1", targetInput = "logicIn" }
                        }
                    },
                    new {
                        id = "conn2",
                        sourceNodeId = "logicNode",
                        targetNodeId = "outputNode",
                        mappings = new[] {
                            new { sourceOutput = "logicOut", targetInput = "outParam1" }
                        }
                    }
                }
            }), Params(("inParam1", "String")), Outputs(("outParam1", "String")), true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var logicPlugin = Substitute.For<IWorkflowBlockPlugin>();
        logicPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["logicOut"] = "processed-data" });

        var logicFactory = Substitute.For<IWorkflowBlockFactory>();
        logicFactory.BlockTypeId.Returns("logic-block");
        logicFactory.Create().Returns(logicPlugin);
        Declare(logicFactory, ["logicIn"], ["logicOut"]);

        var registry = new WorkflowBlockRegistry([logicFactory], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));
        var inputParams = new Dictionary<string, object?> { ["inParam1"] = "initial-data" };

        var result = await engine.ExecuteAsync(workflow.Id, null, inputParams);

        result.Should().ContainKey("outParam1").WhoseValue.Should().Be("processed-data");

        await logicPlugin.Received(1).ExecuteAsync(
            Arg.Is<IReadOnlyDictionary<string, object?>>(d => d["logicIn"] as string == "initial-data"),
            Arg.Any<WorkflowBlockContext>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_runs_CSharpScriptBlock_with_config_successfully()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_runs_CSharpScriptBlock_with_config_successfully));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var compiler = new CSharpScriptCompiler();
        _serviceProvider.GetService(typeof(CSharpScriptCompiler)).Returns(compiler);

        var scriptServices = new ServiceCollection();
        scriptServices.AddScoped<Reeve.Application.Devices.IDeviceService>(_ => Substitute.For<Reeve.Application.Devices.IDeviceService>());
        scriptServices.AddSingleton(Substitute.For<System.Net.Http.IHttpClientFactory>());
        var scriptProvider = scriptServices.BuildServiceProvider();
        var hostFactory = new ScriptHostServicesFactory(
            scriptProvider.GetRequiredService<IServiceScopeFactory>(),
            scriptProvider.GetRequiredService<System.Net.Http.IHttpClientFactory>());
        _serviceProvider.GetService(typeof(IScriptHostServicesFactory)).Returns(hostFactory);

        var script = "Output[\"result\"] = (double)Input[\"val\"] * 2;";
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[] {
                    new { id = "inputNode", blockTypeId = "WorkflowInput" },
                    new {
                        id = "node1",
                        blockTypeId = "CSharpScript",
                        configuration = new Dictionary<string, object>
                        {
                            ["Code"] = script,
                            ["InputPorts"] = """[{"name":"val","type":"Number"}]""",
                            ["OutputPorts"] = """[{"name":"result","type":"Number"}]"""
                        }
                    },
                    new { id = "wfout", blockTypeId = "WorkflowOutput" }
                },
                edges = new[] {
                    new {
                        id = "conn1",
                        sourceNodeId = "inputNode",
                        targetNodeId = "node1",
                        mappings = new[] {
                            new { sourceOutput = "val", targetInput = "val" }
                        }
                    },
                    new {
                        id = "c_out",
                        sourceNodeId = "node1",
                        targetNodeId = "wfout",
                        mappings = new[] {
                            new { sourceOutput = "result", targetInput = "final" }
                        }
                    }
                }
            }), Params(("val", "Number")), Outputs(("final", "Number")), true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var authService = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        authService.GetPermissionCodesAsync(userId, Arg.Any<CancellationToken>())
            .Returns((IReadOnlyCollection<string>)[Reeve.Domain.Permissions.PermissionCodes.WorkflowsScripting]);
        _serviceProvider.GetService(typeof(Reeve.Application.Authorization.IAuthorizationService)).Returns(authService);

        var factory = new CSharpScriptBlockFactory();
        var registry = new WorkflowBlockRegistry([factory], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));
        var result = await engine.ExecuteAsync(workflow.Id, null,
            new Dictionary<string, object?> { ["val"] = 21d });

        result.Should().ContainKey("final").WhoseValue.Should().Be(42d);
        var log = db.WorkflowStore().WorkflowExecutionLogs.Single();
        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
    }

    [Fact]
    public async Task ExecuteAsync_executes_sub_canvas_via_inline_executor()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_executes_sub_canvas_via_inline_executor));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var innerBlock = new InnerSubCanvasBlock();
        var innerFactory = new InnerSubCanvasBlockFactory(innerBlock);

        var subCanvasNodeJson = new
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
                    mappings = new[] { new { sourceOutput = "innerOut", targetInput = "innerOut" } }
                }
            }
        };

        var controlPlugin = new SubCanvasControlPlugin("Branch");
        var controlFactory = new SubCanvasControlBlockFactory(controlPlugin, ["Branch"]);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "start", blockTypeId = "WorkflowInput" },
                    new
                    {
                        id = "controlNode",
                        blockTypeId = "control-block",
                        subCanvases = new Dictionary<string, object>
                        {
                            ["Branch"] = subCanvasNodeJson
                        }
                    },
                    new { id = "wfout", blockTypeId = "WorkflowOutput" }
                },
                edges = new object[]
                {
                    new { id = "c_start", sourceNodeId = "start", targetNodeId = "controlNode" },
                    new { id = "c_out", sourceNodeId = "controlNode", targetNodeId = "wfout",
                          mappings = new[] { new { sourceOutput = "SubResult", targetInput = "final" } } }
                }
            }), null, Outputs(("final", "String")), true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var registry = new WorkflowBlockRegistry([controlFactory, innerFactory], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));
        var result = await engine.ExecuteAsync(workflow.Id, null, null);

        result.Should().ContainKey("final").WhoseValue.Should().Be("executed-in-branch");
        innerBlock.WasExecuted.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_provides_SubCanvasExecutor_only_for_blocks_with_sub_canvas_names()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_provides_SubCanvasExecutor_only_for_blocks_with_sub_canvas_names));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        WorkflowBlockContext? capturedContext = null;

        var blockPlugin = Substitute.For<IWorkflowBlockPlugin>();
        blockPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                capturedContext = ci.Arg<WorkflowBlockContext>();
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
            });

        var blockFactory = Substitute.For<IWorkflowBlockFactory>();
        blockFactory.BlockTypeId.Returns("plain-block");
        blockFactory.DisplayName.Returns("Plain Block");
        blockFactory.SubCanvasNames.Returns([]);
        blockFactory.Create().Returns(blockPlugin);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new[]
                {
                    new { id = "start", blockTypeId = "WorkflowInput" },
                    new { id = "n1", blockTypeId = "plain-block" }
                },
                edges = new[]
                {
                    new { id = "c_start", sourceNodeId = "start", targetNodeId = "n1" }
                }
            }),
            null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var registry = new WorkflowBlockRegistry([blockFactory], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));
        await engine.ExecuteAsync(workflow.Id, null, null);

        capturedContext.Should().NotBeNull();
        capturedContext!.SubCanvasExecutor.Should().BeNull();
    }

    private static BlockPortDefinition Text(string name) => new(name, name, PortValueType.String, false);

    private sealed class InnerSubCanvasBlock : IWorkflowBlockPlugin
    {
        public bool WasExecuted { get; private set; }

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs,
            WorkflowBlockContext context,
            CancellationToken cancellationToken)
        {
            WasExecuted = true;
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?> { ["innerOut"] = "executed-in-branch" });
        }
    }

    private sealed class InnerSubCanvasBlockFactory(InnerSubCanvasBlock plugin) : IWorkflowBlockFactory
    {
        public string BlockTypeId => "inner-block";
        public string DisplayName => "Inner Block";
        public string Description => "Test inner block";
        public string Category => "Test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [Text("innerOut")];
        public IWorkflowBlockPlugin Create() => plugin;
    }

    private sealed class SubCanvasControlPlugin(string subCanvasName) : IWorkflowBlockPlugin
    {
        public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs,
            WorkflowBlockContext context,
            CancellationToken cancellationToken)
        {
            var subResult = await context.SubCanvasExecutor!.ExecuteAsync(subCanvasName, inputs, cancellationToken);
            var value = subResult.TryGetValue("innerOut", out var v) ? v : null;
            return new Dictionary<string, object?> { ["SubResult"] = value };
        }
    }

    private sealed class SubCanvasControlBlockFactory(
        SubCanvasControlPlugin plugin,
        IReadOnlyCollection<string> subCanvasNames) : IWorkflowBlockFactory
    {
        public string BlockTypeId => "control-block";
        public string DisplayName => "Control Block";
        public string Description => "Test control block with sub-canvas";
        public string Category => "Test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [Text("SubResult")];
        public IReadOnlyCollection<string> SubCanvasNames => subCanvasNames;
        public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasOutputs(string subCanvasName) =>
            subCanvasNames.Contains(subCanvasName) ? [Text("innerOut")] : [];
        public IWorkflowBlockPlugin Create() => plugin;
    }

    [Fact]
    public async Task ExecuteAsync_handles_passthrough_correctly()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_handles_passthrough_correctly));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var workflowDefinition = new
        {
            nodes = new object[] {
                new { id = "inputNode", blockTypeId = "WorkflowInput" },
                new { id = "passthroughNode", blockTypeId = "logic-block", passthrough = new[] { "thermostat" } },
                new { id = "outputNode", blockTypeId = "WorkflowOutput" }
            },
            edges = new[] {
                new {
                    id = "conn1",
                    sourceNodeId = "inputNode",
                    targetNodeId = "passthroughNode",
                    mappings = new[] {
                        new { sourceOutput = "sensor", targetInput = "logicIn" },
                        new { sourceOutput = "thermostat", targetInput = "thermostat" }
                    }
                },
                new {
                    id = "conn2",
                    sourceNodeId = "passthroughNode",
                    targetNodeId = "outputNode",
                    mappings = new[] {
                        new { sourceOutput = "logicOut", targetInput = "result" },
                        new { sourceOutput = "thermostat", targetInput = "thermostatOut" }
                    }
                }
            }
        };

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test Passthrough", null,
            JsonSerializer.Serialize(workflowDefinition), Params(("sensor", "String"), ("thermostat", "Number")), Outputs(("result", "String"), ("thermostatOut", "Number")), true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var logicPlugin = Substitute.For<IWorkflowBlockPlugin>();
        logicPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["logicOut"] = "processed-sensor" });

        var logicFactory = Substitute.For<IWorkflowBlockFactory>();
        logicFactory.BlockTypeId.Returns("logic-block");
        logicFactory.DisplayName.Returns("Logic Block");
        logicFactory.Create().Returns(logicPlugin);
        Declare(logicFactory, ["logicIn"], ["logicOut"]);

        var registry = new WorkflowBlockRegistry([logicFactory], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));
        var inputParams = new Dictionary<string, object?> {
            ["sensor"] = "sensor-data",
            ["thermostat"] = 22.5
        };

        var result = await engine.ExecuteAsync(workflow.Id, null, inputParams);

        result.Should().ContainKey("result").WhoseValue.Should().Be("processed-sensor");
        result.Should().ContainKey("thermostatOut").WhoseValue.Should().Be(22.5);

        await logicPlugin.Received(1).ExecuteAsync(
            Arg.Is<IReadOnlyDictionary<string, object?>>(d =>
                d["logicIn"] as string == "sensor-data" &&
                Convert.ToDouble(d["thermostat"]) == 22.5),
            Arg.Any<WorkflowBlockContext>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_GetDevices_handles_Room_object_correctly()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_GetDevices_handles_Room_object_correctly));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var homeId = Guid.NewGuid();
        db.SeedHome(homeId);

        var room = new Room(Guid.NewGuid(), homeId, "Living Room", 1, "sofa", DateTimeOffset.UtcNow);
        var source1 = new DeviceSource(Guid.NewGuid(), "d1", "Light", "1.0.0", DateTimeOffset.UtcNow);
        var source2 = new DeviceSource(Guid.NewGuid(), "d2", "Switch", "1.0.0", DateTimeOffset.UtcNow);
        var device1 = new LogicalDevice(Guid.NewGuid(), "Light", "Light", room.Id, source1, DateTimeOffset.UtcNow);
        var device2 = new LogicalDevice(Guid.NewGuid(), "Switch", "Switch", null, source2, DateTimeOffset.UtcNow);
        db.Rooms.Add(room);
        db.LogicalDevices.AddRange(device1, device2);
        await db.SaveChangesAsync();

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        db.UserRoles.Add(new UserRole(userId, Reeve.Infrastructure.Persistence.SeedData.SeedIds.HouseholdMemberRoleId, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        _serviceProvider.GetService(typeof(Reeve.Application.Authorization.IAuthorizationService))
            .Returns(new Reeve.Infrastructure.Authentication.AuthorizationService(db, HomeConfigs.Over(db), new TestClock(DateTimeOffset.UtcNow)));

        var workflowDefinition = new
        {
            nodes = new object[] {
                new { id = "start", blockTypeId = "WorkflowInput" },
                new {
                    id = "roomsNode",
                    blockTypeId = "GetRooms"
                },
                new {
                    id = "iterateNode",
                    blockTypeId = "IterateOver",
                    subCanvases = new Dictionary<string, object>
                    {
                        ["Body"] = new
                        {
                            nodes = new object[] {
                                new { id = "subInput", blockTypeId = "WorkflowInput" },
                                new { id = "devicesNode", blockTypeId = "GetDevices" },
                                new { id = "subOutput", blockTypeId = "WorkflowOutput" }
                            },
                            edges = new[] {
                                new {
                                    id = "conn_internal",
                                    sourceNodeId = "subInput",
                                    targetNodeId = "devicesNode",
                                    mappings = new[] {
                                        new { sourceOutput = "Item", targetInput = "Room" }
                                    }
                                },
                                new {
                                    id = "conn_output",
                                    sourceNodeId = "devicesNode",
                                    targetNodeId = "subOutput",
                                    mappings = new[] {
                                        new { sourceOutput = "Devices", targetInput = "Result" }
                                    }
                                }
                            }
                        }
                    }
                }
            },
            edges = new object[] {
                new { id = "c_start", sourceNodeId = "start", targetNodeId = "roomsNode" },
                new {
                    id = "conn1",
                    sourceNodeId = "roomsNode",
                    targetNodeId = "iterateNode",
                    mappings = new[] {
                        new { sourceOutput = "Rooms", targetInput = "Collection" }
                    }
                }
            }
        };

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(workflowDefinition), null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var registry = new WorkflowBlockRegistry([
            new GetRoomsBlockFactory(),
            new IterateOverBlockFactory(),
            new GetDevicesBlockFactory()
        ], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));
        using var observationScope = ReeveWorkflow.Abstractions.WorkflowRunObservationScope.Push(
            new ReeveWorkflow.Abstractions.WorkflowRunObservation { RecordLogEntries = true });
        var result = await engine.ExecuteAsync(workflow.Id, null, null);

        var logEntries = db.WorkflowStore().WorkflowExecutionLogEntries
            .Where(e => e.BlockTypeId == "GetDevices" && e.Message.Contains("completed with 1 outputs"))
            .ToList();

        logEntries.Should().NotBeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_records_three_steps_in_correct_order_for_three_block_workflow()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_records_three_steps_in_correct_order_for_three_block_workflow));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Three Block", null,
            JsonSerializer.Serialize(new
            {
                nodes = new[]
                {
                    new { id = "start", blockTypeId = "WorkflowInput" },
                    new { id = "n1", blockTypeId = "block-a" },
                    new { id = "n2", blockTypeId = "block-b" },
                    new { id = "n3", blockTypeId = "block-c" }
                },
                edges = new object[]
                {
                    new { id = "c_start", sourceNodeId = "start", targetNodeId = "n1" },
                    new { id = "c1", sourceNodeId = "n1", targetNodeId = "n2", mappings = new[] { new { sourceOutput = "out", targetInput = "in" } } },
                    new { id = "c2", sourceNodeId = "n2", targetNodeId = "n3", mappings = new[] { new { sourceOutput = "out", targetInput = "in" } } }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        static IWorkflowBlockFactory MakeFactory(string typeId, Dictionary<string, object?> outputs)
        {
            var plugin = Substitute.For<IWorkflowBlockPlugin>();
            plugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
                .Returns(outputs);
            var factory = Substitute.For<IWorkflowBlockFactory>();
            factory.BlockTypeId.Returns(typeId);
            factory.DisplayName.Returns(typeId);
            factory.Create().Returns(plugin);
            Declare(factory, ["in"], ["out"]);
            return factory;
        }

        var registry = new WorkflowBlockRegistry([
            MakeFactory("block-a", new Dictionary<string, object?> { ["out"] = "a-result" }),
            MakeFactory("block-b", new Dictionary<string, object?> { ["out"] = "b-result" }),
            MakeFactory("block-c", new Dictionary<string, object?> { ["out"] = "c-result" }),
        ], [], true);

        var options = Microsoft.Extensions.Options.Options.Create(
            new Reeve.Infrastructure.Configuration.WorkflowOptions { TraceMode = ReeveWorkflow.Core.Model.WorkflowTraceMode.Full });
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, options);

        await engine.ExecuteAsync(workflow.Id, null, null);

        var steps = db.WorkflowStore().WorkflowExecutionSteps.OrderBy(s => s.SortOrder).ToList();
        steps.Should().HaveCount(3);
        steps[0].NodeType.Should().Be("block-a");
        steps[0].SortOrder.Should().Be(0);
        steps[0].Status.Should().Be(WorkflowExecutionStepStatus.Succeeded);
        steps[1].NodeType.Should().Be("block-b");
        steps[1].SortOrder.Should().Be(1);
        steps[2].NodeType.Should().Be("block-c");
        steps[2].SortOrder.Should().Be(2);
    }

    [Fact]
    public async Task ExecuteAsync_masks_sensitive_inputs_in_step_trace()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_masks_sensitive_inputs_in_step_trace));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflowDef = new
        {
            nodes = new object[]
            {
                new { id = "start", blockTypeId = "WorkflowInput" },
                new
                {
                    id = "n1",
                    blockTypeId = "secret-block",
                    configuration = new Dictionary<string, object> { ["password"] = "super-secret", ["normalKey"] = "normal-value" }
                }
            },
            edges = new object[]
            {
                new { id = "c_start", sourceNodeId = "start", targetNodeId = "n1" }
            }
        };
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Sensitive", null,
            JsonSerializer.Serialize(workflowDef),
            null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var plugin = Substitute.For<IWorkflowBlockPlugin>();
        plugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["result"] = "ok" });
        var factory = Substitute.For<IWorkflowBlockFactory>();
        factory.BlockTypeId.Returns("secret-block");
        factory.DisplayName.Returns("Secret Block");
        factory.Create().Returns(plugin);

        var registry = new WorkflowBlockRegistry([factory], [], true);
        var options = Microsoft.Extensions.Options.Options.Create(
            new Reeve.Infrastructure.Configuration.WorkflowOptions { TraceMode = ReeveWorkflow.Core.Model.WorkflowTraceMode.Full });
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, options);

        await engine.ExecuteAsync(workflow.Id, null, null);

        var steps = db.WorkflowStore().WorkflowExecutionSteps.ToList();
        steps.Should().HaveCount(1);
        var step = steps[0];
        step.InputsJson.Should().NotBeNull();
        step.InputsJson.Should().Contain("***");
        step.InputsJson.Should().NotContain("super-secret");
        step.InputsJson.Should().Contain("normal-value");
    }

    [Fact]
    public async Task ExecuteAsync_workflow_with_timeout_persists_as_TimedOut()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_workflow_with_timeout_persists_as_TimedOut));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "TimeoutTest", null,
            JsonSerializer.Serialize(new
            {
                nodes = new[]
                {
                    new { id = "start", blockTypeId = "WorkflowInput" },
                    new { id = "node1", blockTypeId = "sleep-block" }
                },
                edges = new[]
                {
                    new { id = "c_start", sourceNodeId = "start", targetNodeId = "node1" }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow,
            executionTimeoutSeconds: 1);
        await db.SeedWorkflowAsync(workflow);

        var blockPlugin = Substitute.For<IWorkflowBlockPlugin>();
        blockPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                var ct = ci.ArgAt<CancellationToken>(2);
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>();
            });

        var blockFactory = Substitute.For<IWorkflowBlockFactory>();
        blockFactory.BlockTypeId.Returns("sleep-block");
        blockFactory.DisplayName.Returns("Sleep Block");
        blockFactory.Create().Returns(blockPlugin);

        var registry = new WorkflowBlockRegistry([blockFactory], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        Func<Task> act = () => engine.ExecuteAsync(workflow.Id, null, null);

        await act.Should().ThrowAsync<OperationCanceledException>();
        var log = db.WorkflowStore().WorkflowExecutionLogs.Single();
        log.Status.Should().Be(WorkflowExecutionStatus.TimedOut);
        log.ErrorMessage.Should().Contain("timed out");
    }

    [Fact]
    public async Task ExecuteAsync_workflow_with_external_cancellation_persists_as_Cancelled()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_workflow_with_external_cancellation_persists_as_Cancelled));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "CancelTest", null,
            JsonSerializer.Serialize(new
            {
                nodes = new[]
                {
                    new { id = "start", blockTypeId = "WorkflowInput" },
                    new { id = "node1", blockTypeId = "blocking-block" }
                },
                edges = new[]
                {
                    new { id = "c_start", sourceNodeId = "start", targetNodeId = "node1" }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var blockPlugin = Substitute.For<IWorkflowBlockPlugin>();
        blockPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                var ct = ci.ArgAt<CancellationToken>(2);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>();
            });

        var blockFactory = Substitute.For<IWorkflowBlockFactory>();
        blockFactory.BlockTypeId.Returns("blocking-block");
        blockFactory.DisplayName.Returns("Blocking Block");
        blockFactory.Create().Returns(blockPlugin);

        var registry = new WorkflowBlockRegistry([blockFactory], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        using var externalCts = new CancellationTokenSource();
        externalCts.CancelAfter(TimeSpan.FromMilliseconds(250));

        Func<Task> act = () => engine.ExecuteAsync(workflow.Id, null, null, cancellationToken: externalCts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        var log = db.WorkflowStore().WorkflowExecutionLogs.Single();
        log.Status.Should().Be(WorkflowExecutionStatus.Cancelled);
        log.ErrorMessage.Should().Be("Workflow execution was cancelled.");
    }

    [Fact]
    public async Task ExecuteAsync_IfElse_projects_branch_output_onto_declared_port()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_IfElse_projects_branch_output_onto_declared_port));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var thenCanvas = new
        {
            nodes = new object[] {
                new { id = "subInput", blockTypeId = "WorkflowInput" },
                new { id = "thenOut", blockTypeId = "WorkflowOutput" }
            },
            edges = new object[] {
                new { id = "tc", sourceNodeId = "subInput", targetNodeId = "thenOut",
                      mappings = new Dictionary<string, object> { ["warmTemp"] = new { type = "literal", literalValue = "warm" } } }
            }
        };
        var elseCanvas = new
        {
            nodes = new object[] {
                new { id = "subInput2", blockTypeId = "WorkflowInput" },
                new { id = "elseOut", blockTypeId = "WorkflowOutput" }
            },
            edges = new object[] {
                new { id = "ec", sourceNodeId = "subInput2", targetNodeId = "elseOut",
                      mappings = new Dictionary<string, object> { ["coolTemp"] = new { type = "literal", literalValue = "cool" } } }
            }
        };

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "wfin", blockTypeId = "WorkflowInput" },
                    new
                    {
                        id = "ifnode",
                        blockTypeId = "IfElse",
                        outputPorts = new[]
                        {
                            new { name = "setpoint", displayName = "Setpoint", type = "String",
                                  sources = new Dictionary<string,string> { ["Then"] = "warmTemp", ["Else"] = "coolTemp" } }
                        },
                        subCanvases = new Dictionary<string, object> { ["Then"] = thenCanvas, ["Else"] = elseCanvas }
                    },
                    new { id = "wfout", blockTypeId = "WorkflowOutput" }
                },
                edges = new object[]
                {
                    new { id = "c1", sourceNodeId = "wfin", targetNodeId = "ifnode",
                          mappings = new[] { new { sourceOutput = "Condition", targetInput = "Condition" } } },
                    new { id = "c2", sourceNodeId = "ifnode", targetNodeId = "wfout",
                          mappings = new[] { new { sourceOutput = "setpoint", targetInput = "result" } } }
                }
            }), Params(("Condition", "Boolean")), Outputs(("result", "String")), true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var registry = new WorkflowBlockRegistry([new IfElseBlockFactory()], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        var result = await engine.ExecuteAsync(workflow.Id, null,
            new Dictionary<string, object?> { ["Condition"] = true });

        result.Should().ContainKey("result").WhoseValue.Should().Be("warm");

        var elseResult = await engine.ExecuteAsync(workflow.Id, null,
            new Dictionary<string, object?> { ["Condition"] = false });

        elseResult.Should().ContainKey("result").WhoseValue.Should().Be("cool");
    }

    [Fact]
    public async Task ExecuteAsync_redacts_sensitive_keys_in_OutputsJson()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_redacts_sensitive_keys_in_OutputsJson));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "RedactionTest", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "wf-in",  blockTypeId = "WorkflowInput" },
                    new { id = "wf-out", blockTypeId = "WorkflowOutput" }
                },
                edges = new object[]
                {
                    new
                    {
                        id = "c1",
                        sourceNodeId = "wf-in",
                        targetNodeId = "wf-out",
                        mappings = new object[]
                        {
                            new { sourceOutput = "safe-value", targetInput = "result" },
                            new { sourceOutput = "secret",     targetInput = "token"  }
                        }
                    }
                }
            }), Params(("safe-value", "String"), ("secret", "String")), Outputs(("result", "String"), ("token", "String")), true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var registry = new WorkflowBlockRegistry([], [], true);
        var engine = TestWorkflowEngine.Create(
            _scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        const string secretValue = "super-secret-bearer-xyz";
        var result = await engine.ExecuteAsync(workflow.Id, null,
            new Dictionary<string, object?>
            {
                ["safe-value"] = "open-value",
                ["secret"]     = secretValue
            });

        result.Should().ContainKey("result");
        result.Should().ContainKey("token");

        db.ClearBoth();
        var log = await db.WorkflowStore().WorkflowExecutionLogs
            .SingleAsync(e => e.WorkflowId == workflow.Id);
        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        log.OutputsJson.Should().NotBeNull();
        log.OutputsJson.Should().NotContain(secretValue,
            "sensitive output keys must be masked in the persisted run log");
        log.OutputsJson.Should().Contain("***",
            "the mask sentinel must appear in place of the secret value");
        log.OutputsJson.Should().Contain("open-value",
            "non-sensitive keys must be stored verbatim");
    }

    [Fact]
    public async Task ExecuteAsync_exposes_the_trigger_payload_to_expressions()
    {
        var db = TestDbContextFactory.Create(nameof(ExecuteAsync_exposes_the_trigger_payload_to_expressions));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "TriggerNamespace", null,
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
                            ["Message"] = "expr:\"person in \" + jsonPath(${trigger.zone}, \"$\", \"String\")",
                            ["TriggerId"] = "expr:${trigger.id}",
                            ["FiredAt"] = "expr:${trigger.firedAt}"
                        }
                    },
                    new
                    {
                        id = "notify-again",
                        blockTypeId = "notify-block",
                        configuration = new Dictionary<string, object?>
                        {
                            ["Message"] = "expr:jsonPath(${trigger.zone}, \"$\", \"String\")",
                            ["FiredAt"] = "expr:${trigger.firedAt}",
                            ["Scratch"] = "expr:jsonPath(${trigger.scratch1}, \"$\", \"Boolean?\")"
                        }
                    }
                },
                edges = new object[]
                {
                    new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "notify" },
                    new { id = "c2", sourceNodeId = "notify", targetNodeId = "notify-again" }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var automation = new Automation(Guid.NewGuid(), "TriggerNamespace", null, workflow.Id, null,
            true, false, userId, DateTimeOffset.UtcNow);
        db.Automations.Add(automation);
        var triggerId = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(triggerId, automation.Id,
            "camera.objectDetected", "{}", true, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var firePayload = new Dictionary<string, object?>
        {
            ["zone"] = "driveway",
            ["objectClass"] = "person",
            ["id"] = "not-the-trigger-id"
        };

        var seenInputs = new List<IReadOnlyDictionary<string, object?>>();
        var plugin = Substitute.For<IWorkflowBlockPlugin>();
        plugin.ExecuteAsync(
                Arg.Do<IReadOnlyDictionary<string, object?>>(inputs =>
                {
                    seenInputs.Add(inputs);
                    firePayload["zone"] = "backyard";
                    firePayload[$"scratch{seenInputs.Count}"] = true;
                }),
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
            fire: new ReeveWorkflow.Abstractions.WorkflowFire { TriggerId = triggerId, Payload = firePayload },
            inputParameters: null);

        seenInputs.Should().HaveCount(2, "both blocks must have run");
        seenInputs[0]["Message"].Should().Be("person in driveway");
        seenInputs[0]["TriggerId"].Should().Be(triggerId.ToString(),
            "a payload key called 'id' must lose to the host's");

        seenInputs[1]["FiredAt"].Should().BeOfType<DateTimeOffset>().And.Be(seenInputs[0]["FiredAt"],
            "${trigger.firedAt} must not drift down the graph");
        seenInputs[1]["Message"].Should().Be("driveway",
            "the run reads its own snapshot, so the first block editing the fire's dictionary changes nothing");
        seenInputs[1]["Scratch"].Should().BeNull(
            "a key the first block added to the fire's dictionary is not a trigger field the run can see");
    }

    [Fact]
    public async Task ResumeFromSuspensionAsync_still_sees_the_trigger_payload()
    {
        var db = TestDbContextFactory.Create(nameof(ResumeFromSuspensionAsync_still_sees_the_trigger_payload));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);
        _serviceProvider.GetService(typeof(IAuditWriter)).Returns(Substitute.For<IAuditWriter>());

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var triggerId = Guid.NewGuid();
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "ResumeTriggerNamespace", null,
            JsonSerializer.Serialize(new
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
                            ["TriggerIds"] = triggerId.ToString(),
                            ["TimeoutSeconds"] = 600
                        }
                    },
                    new
                    {
                        id = "notify",
                        blockTypeId = "notify-block",
                        configuration = new Dictionary<string, object?>
                        {
                            ["Message"] = "expr:\"person in \" + jsonPath(${trigger.zone}, \"$\", \"String\")",
                            ["TriggerId"] = "expr:${trigger.id}",
                            ["FiredAt"] = "expr:${trigger.firedAt}"
                        }
                    }
                },
                edges = new object[]
                {
                    new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "waiter" },
                    new { id = "c2", sourceNodeId = "waiter", targetNodeId = "notify" }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var automation = new Automation(Guid.NewGuid(), "ResumeTriggerNamespace", null, workflow.Id, null,
            true, false, userId, DateTimeOffset.UtcNow);
        db.Automations.Add(automation);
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

        var registry = new WorkflowBlockRegistry([new WaitForTriggerBlockFactory(), factory], [], true);
        var options = Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions());
        var suspensions = new WorkflowSuspensionService(
            _scopeFactory, TestDomainMetrics.Create());
        var engine = TestWorkflowEngine.Create(
            _scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, options,
            suspensionService: suspensions);

        var firedAt = new DateTimeOffset(2026, 8, 24, 23, 14, 5, TimeSpan.Zero);
        await engine.ExecuteAsync(workflow.Id,
            fire: new ReeveWorkflow.Abstractions.WorkflowFire
            {
                TriggerId = triggerId,
                FiredAtUtc = firedAt,
                Payload = new Dictionary<string, object?> { ["zone"] = "driveway", ["objectClass"] = "person" }
            },
            inputParameters: null);
        seenInputs.Should().BeNull("the notification is after the wait, which parked the run");

        db.ClearBoth();
        var suspension = await db.WorkflowStore().WorkflowSuspensions.AsNoTracking()
            .SingleAsync(row => row.WorkflowId == workflow.Id);

        var resumer = TestWorkflowEngine.Resumer(
            _scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, options,
            suspensionService: suspensions);
        await resumer.ResumeFromSuspensionAsync(new ResumeContext
        {
            SuspensionId = suspension.Id,
            ExecutionLogId = suspension.ExecutionLogId,
            WorkflowId = suspension.WorkflowId,
            BlockId = suspension.BlockId,
            Kind = suspension.Kind,
            OutcomeJson = """{"outcome":"satisfied"}""",
            StatePayloadJson = suspension.StatePayloadJson,
            SuspendedAtUtc = suspension.SuspendedAtUtc
        }, CancellationToken.None);

        seenInputs.Should().NotBeNull("the block after the wait must have run");
        seenInputs!["Message"].Should().Be("person in driveway",
            "the envelope has to survive the wait, or every expression after a wait resolves to null");
        seenInputs["TriggerId"].Should().Be(triggerId.ToString(),
            "the trigger that fired is read back from the parked row, not lost with the caller");
        seenInputs["FiredAt"].Should().BeOfType<DateTimeOffset>().And.Be(firedAt,
            "a non-null assertion would also pass on the fallback to ctx.SuspendedAtUtc, which is what a " +
            "reader sees when the persisted fire time was never written at all");
    }
}
