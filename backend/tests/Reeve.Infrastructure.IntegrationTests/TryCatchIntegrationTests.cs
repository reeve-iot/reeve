using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class TryCatchIntegrationTests
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly IServiceScope _scope = Substitute.For<IServiceScope>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();

    public TryCatchIntegrationTests()
    {
        _scopeFactory.CreateScope().Returns(_scope);
        _scope.ServiceProvider.Returns(_serviceProvider);
    }

    [Fact]
    public async Task TryCatch_handles_exception_in_subcanvas()
    {
        var db = TestDbContextFactory.Create(nameof(TryCatch_handles_exception_in_subcanvas));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "TryCatch Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "wfInput", blockTypeId = "WorkflowInput" },
                    new { id = "tryCatchNode", blockTypeId = "TryCatch",
                        outputPorts = new[] { new { name = "CatchedMessage", type = "String",
                            sources = new Dictionary<string, string> { ["Catch"] = "CatchedMessage" } } },
                        subCanvases = new Dictionary<string, object>
                        {
                            ["Try"] = new { nodes = new[] { new { id = "failNode", blockTypeId = "fail-block" } } },
                            ["Catch"] = new { nodes = new[] { new { id = "catchInput", blockTypeId = "WorkflowInput" }, new { id = "catchOutput", blockTypeId = "WorkflowOutput" } },
                                              edges = new[] { new { sourceNodeId = "catchInput", targetNodeId = "catchOutput", mappings = new[] { new { sourceOutput = "Message", targetInput = "CatchedMessage" } } } } },
                            ["Finally"] = new { nodes = new[] { new { id = "finallyNode", blockTypeId = "test-block" } } }
                        }
                    },
                    new { id = "wfOutput", blockTypeId = "WorkflowOutput" }
                },
                edges = new object[]
                {
                    new { sourceNodeId = "wfInput", targetNodeId = "tryCatchNode", mappings = Array.Empty<object>() },
                    new { sourceNodeId = "tryCatchNode", targetNodeId = "wfOutput", mappings = new[] { new { sourceOutput = "CaughtError", targetInput = "HasError" }, new { sourceOutput = "ErrorMessage", targetInput = "ResultError" } } }
                }
            }), null, """[{"name":"ResultError","type":"String"},{"name":"HasError","type":"Boolean"}]""", true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var failPlugin = Substitute.For<IWorkflowBlockPlugin>();
        failPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyDictionary<string, object?>>(new Exception("kaboom")));

        var failFactory = Substitute.For<IWorkflowBlockFactory>();
        failFactory.BlockTypeId.Returns("fail-block");
        failFactory.Create().Returns(failPlugin);

        var testPlugin = Substitute.For<IWorkflowBlockPlugin>();
        testPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?>());
        var testFactory = Substitute.For<IWorkflowBlockFactory>();
        testFactory.BlockTypeId.Returns("test-block");
        testFactory.Create().Returns(testPlugin);

        var registry = new WorkflowBlockRegistry([new TryCatchBlockFactory(), failFactory, testFactory], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        using var observationScope = ReeveWorkflow.Abstractions.WorkflowRunObservationScope.Push(
            new ReeveWorkflow.Abstractions.WorkflowRunObservation { RecordLogEntries = true });
        var result = await engine.ExecuteAsync(workflow.Id, null, null);

        result["ResultError"].Should().Be("kaboom");

        var log = db.WorkflowStore().WorkflowExecutionLogs.Single();
        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded);

        await failPlugin.Received(1).ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>());
        await testPlugin.Received(1).ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TryCatch_finally_output_overrides_try_output_on_declared_port()
    {
        var db = TestDbContextFactory.Create(nameof(TryCatch_finally_output_overrides_try_output_on_declared_port));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "TC LWW", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "wfin", blockTypeId = "WorkflowInput" },
                    new
                    {
                        id = "tc",
                        blockTypeId = "TryCatch",
                        outputPorts = new object[]
                        {
                            new
                            {
                                name = "value",
                                displayName = "Value",
                                type = "String",
                                sources = new Dictionary<string, string>
                                {
                                    ["Try"] = "tryVal",
                                    ["Finally"] = "finVal"
                                }
                            }
                        },
                        subCanvases = new Dictionary<string, object>
                        {
                            ["Try"] = new
                            {
                                nodes = new object[]
                                {
                                    new { id = "tryIn",  blockTypeId = "WorkflowInput"  },
                                    new { id = "tryOut", blockTypeId = "WorkflowOutput" }
                                },
                                edges = new object[]
                                {
                                    new
                                    {
                                        id = "tryC",
                                        sourceNodeId = "tryIn",
                                        targetNodeId = "tryOut",
                                        mappings = new Dictionary<string, object>
                                        {
                                            ["tryVal"] = new { type = "literal", literalValue = "from-try" }
                                        }
                                    }
                                }
                            },
                            ["Catch"] = new
                            {
                                nodes = new object[] { new { id = "catchNoop", blockTypeId = "WorkflowInput" } }
                            },
                            ["Finally"] = new
                            {
                                nodes = new object[]
                                {
                                    new { id = "finIn",  blockTypeId = "WorkflowInput"  },
                                    new { id = "finOut", blockTypeId = "WorkflowOutput" }
                                },
                                edges = new object[]
                                {
                                    new
                                    {
                                        id = "finC",
                                        sourceNodeId = "finIn",
                                        targetNodeId = "finOut",
                                        mappings = new Dictionary<string, object>
                                        {
                                            ["finVal"] = new { type = "literal", literalValue = "from-finally" }
                                        }
                                    }
                                }
                            }
                        }
                    },
                    new { id = "wfout", blockTypeId = "WorkflowOutput" }
                },
                edges = new object[]
                {
                    new
                    {
                        id = "c1",
                        sourceNodeId = "wfin",
                        targetNodeId = "tc",
                        mappings = Array.Empty<object>()
                    },
                    new
                    {
                        id = "c2",
                        sourceNodeId = "tc",
                        targetNodeId = "wfout",
                        mappings = new[] { new { sourceOutput = "value", targetInput = "result" } }
                    }
                }
            }), null, """[{"name":"result","type":"String"}]""", true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var registry = new WorkflowBlockRegistry([new TryCatchBlockFactory()], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        var result = await engine.ExecuteAsync(workflow.Id, null, null);

        result.Should().ContainKey("result").WhoseValue.Should().Be("from-finally");
    }

    [Fact]
    public async Task Rethrow_bubbles_up_to_engine()
    {
        var db = TestDbContextFactory.Create(nameof(Rethrow_bubbles_up_to_engine));
        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Rethrow Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "wfInput", blockTypeId = "WorkflowInput" },
                    new { id = "tryCatchNode", blockTypeId = "TryCatch", subCanvases = new Dictionary<string, object>
                        {
                            ["Try"] = new { nodes = new[] { new { id = "failNode", blockTypeId = "fail-block" } } },
                            ["Catch"] = new { nodes = new[] { new { id = "rethrowNode", blockTypeId = "Rethrow" } } },
                            ["Finally"] = new { nodes = new[] { new { id = "testNode", blockTypeId = "test-block" } } }
                        }
                    }
                },
                edges = new object[]
                {
                    new { sourceNodeId = "wfInput", targetNodeId = "tryCatchNode", mappings = Array.Empty<object>() }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);

        var failPlugin = Substitute.For<IWorkflowBlockPlugin>();
        failPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyDictionary<string, object?>>(new Exception("kaboom")));

        var failFactory = Substitute.For<IWorkflowBlockFactory>();
        failFactory.BlockTypeId.Returns("fail-block");
        failFactory.Create().Returns(failPlugin);

        var testPlugin = Substitute.For<IWorkflowBlockPlugin>();
        testPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?>());
        var testFactory = Substitute.For<IWorkflowBlockFactory>();
        testFactory.BlockTypeId.Returns("test-block");
        testFactory.Create().Returns(testPlugin);

        var registry = new WorkflowBlockRegistry([new TryCatchBlockFactory(), new RethrowBlockFactory(), failFactory, testFactory], [], true);
        var engine = TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier, Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        using var observationScope = ReeveWorkflow.Abstractions.WorkflowRunObservationScope.Push(
            new ReeveWorkflow.Abstractions.WorkflowRunObservation { RecordLogEntries = true });
        Func<Task> act = () => engine.ExecuteAsync(workflow.Id, null, null);

        await act.Should().ThrowAsync<SubCanvasRethrowException>().WithMessage("Rethrown from workflow");

        var log = db.WorkflowStore().WorkflowExecutionLogs.Single();
        log.Status.Should().Be(WorkflowExecutionStatus.Failed);

        await testPlugin.Received(1).ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>());
    }
}
