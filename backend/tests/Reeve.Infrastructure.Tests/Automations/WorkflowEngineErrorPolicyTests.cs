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
using Reeve.PluginAbstractions;
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowEngineErrorPolicyTests : IDisposable
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly IServiceScope _scope = Substitute.For<IServiceScope>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();

    private readonly ReeveDbContext _db;

    public WorkflowEngineErrorPolicyTests()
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
        if (await _db.WorkflowStore().Workflows.AnyAsync(w => w.Id == workflow.Id)) return;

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

    [Fact]
    public async Task ExecuteAsync_with_FailWorkflow_error_policy_throws_exception()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[] {
                    new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                    new {
                        id = "node1",
                        blockTypeId = "fail-block",
                        errorPolicy = new { policy = "FailWorkflow" }
                    }
                },
                edges = new[] {
                    new {
                        id = "c0",
                        sourceNodeId = "__workflow_input__",
                        targetNodeId = "node1",
                        mappings = Array.Empty<object>()
                    }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await SeedWorkflowAsync(workflow);

        var blockPlugin = Substitute.For<IWorkflowBlockPlugin>();
        blockPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyDictionary<string, object?>>(new InvalidOperationException("Test error")));

        var blockFactory = Substitute.For<IWorkflowBlockFactory>();
        blockFactory.BlockTypeId.Returns("fail-block");
        blockFactory.DisplayName.Returns("Fail Block");
        blockFactory.Create().Returns(blockPlugin);

        var registry = new WorkflowBlockRegistry([blockFactory], [], true);
        var engine = CreateEngine(registry);

        Func<Task> act = () => engine.ExecuteAsync(workflow.Id, null, null);

        var thrown = await act.Should().ThrowAsync<WorkflowNodeExecutionException>().WithMessage("Test error");
        thrown.Which.InnerException.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("Test error");
        var log = _db.WorkflowStore().WorkflowExecutionLogs.Single();
        log.Status.Should().Be(WorkflowExecutionStatus.Failed);
    }

    [Fact]
    public async Task ExecuteAsync_with_ContinueWithDefault_error_policy_uses_default_output()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);

        var defaultOutput = JsonSerializer.Serialize(new { Result = 42 });
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[] {
                    new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                    new {
                        id = "node1",
                        blockTypeId = "fail-block",
                        errorPolicy = new {
                            policy = "ContinueWithDefault",
                            defaultOutputJson = defaultOutput
                        }
                    },
                    new {
                        id = "node2",
                        blockTypeId = "consumer-block"
                    }
                },
                edges = new object[] {
                    new {
                        id = "c0",
                        sourceNodeId = "__workflow_input__",
                        targetNodeId = "node1",
                        mappings = Array.Empty<object>()
                    },
                    new {
                        id = "conn1",
                        sourceNodeId = "node1",
                        targetNodeId = "node2",
                        mappings = new Dictionary<string, object>
                        {
                            ["InputValue"] = new { type = "direct", sourceOutputName = "Result" }
                        }
                    }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await SeedWorkflowAsync(workflow);

        var failPlugin = Substitute.For<IWorkflowBlockPlugin>();
        failPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyDictionary<string, object?>>(new InvalidOperationException("Expected failure")));

        var consumerPlugin = Substitute.For<IWorkflowBlockPlugin>();
        consumerPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["output"] = "processed" });

        var failFactory = Substitute.For<IWorkflowBlockFactory>();
        failFactory.BlockTypeId.Returns("fail-block");
        failFactory.DisplayName.Returns("Fail Block");
        failFactory.Outputs.Returns([new BlockPortDefinition("Result", "Result", PortValueType.Number, false)]);
        failFactory.Create().Returns(failPlugin);

        var consumerFactory = Substitute.For<IWorkflowBlockFactory>();
        consumerFactory.BlockTypeId.Returns("consumer-block");
        consumerFactory.DisplayName.Returns("Consumer Block");
        consumerFactory.Inputs.Returns([new BlockPortDefinition("InputValue", "Input value", PortValueType.Number, false)]);
        consumerFactory.Create().Returns(consumerPlugin);

        var registry = new WorkflowBlockRegistry([failFactory, consumerFactory], [], true);
        var engine = CreateEngine(registry);

        var result = await engine.ExecuteAsync(workflow.Id, null, null);

        var log = _db.WorkflowStore().WorkflowExecutionLogs.Single();
        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded);

        await consumerPlugin.Received(1).ExecuteAsync(
            Arg.Any<IReadOnlyDictionary<string, object?>>(),
            Arg.Any<WorkflowBlockContext>(),
            Arg.Any<CancellationToken>());

        var lastCall = consumerPlugin.ReceivedCalls().Last();
        var inputsArg = (IReadOnlyDictionary<string, object?>)lastCall.GetArguments()[0]!;
        inputsArg.Should().ContainKey("InputValue");
        inputsArg["InputValue"].Should().Be(42);
    }

    [Fact]
    public async Task ExecuteAsync_with_EmitError_error_policy_produces_error_output()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[] {
                    new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                    new {
                        id = "node1",
                        blockTypeId = "fail-block",
                        errorPolicy = new { policy = "EmitError" }
                    },
                    new {
                        id = "node2",
                        blockTypeId = "error-handler-block"
                    }
                },
                edges = new object[] {
                    new {
                        id = "c0",
                        sourceNodeId = "__workflow_input__",
                        targetNodeId = "node1",
                        mappings = Array.Empty<object>()
                    },
                    new {
                        id = "conn1",
                        sourceNodeId = "node1",
                        targetNodeId = "node2",
                        mappings = new Dictionary<string, object>
                        {
                            ["ErrorMessage"] = new { type = "direct", sourceOutputName = "_error", projection = new { path = "$.message" } }
                        }
                    }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await SeedWorkflowAsync(workflow);

        var failPlugin = Substitute.For<IWorkflowBlockPlugin>();
        failPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyDictionary<string, object?>>(new InvalidOperationException("Test error")));

        var handlerPlugin = Substitute.For<IWorkflowBlockPlugin>();
        handlerPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["handled"] = true });

        var failFactory = Substitute.For<IWorkflowBlockFactory>();
        failFactory.BlockTypeId.Returns("fail-block");
        failFactory.DisplayName.Returns("Fail Block");
        failFactory.Create().Returns(failPlugin);

        var handlerFactory = Substitute.For<IWorkflowBlockFactory>();
        handlerFactory.BlockTypeId.Returns("error-handler-block");
        handlerFactory.DisplayName.Returns("Error Handler Block");
        handlerFactory.Inputs.Returns([new BlockPortDefinition("ErrorMessage", "Error message", PortValueType.String, false)]);
        handlerFactory.Create().Returns(handlerPlugin);

        var registry = new WorkflowBlockRegistry([failFactory, handlerFactory], [], true);
        var engine = CreateEngine(registry);

        var result = await engine.ExecuteAsync(workflow.Id, null, null);

        var log = _db.WorkflowStore().WorkflowExecutionLogs.Single();
        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded);

        await handlerPlugin.Received(1).ExecuteAsync(
            Arg.Is<IReadOnlyDictionary<string, object?>>(d =>
                d.ContainsKey("ErrorMessage") && Equals(d["ErrorMessage"], "Test error")),
            Arg.Any<WorkflowBlockContext>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_with_Skip_error_policy_skips_downstream_nodes()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[] {
                    new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                    new {
                        id = "node1",
                        blockTypeId = "fail-block",
                        errorPolicy = new { policy = "Skip" }
                    },
                    new {
                        id = "node2",
                        blockTypeId = "downstream-block"
                    },
                    new {
                        id = "node3",
                        blockTypeId = "downstream-block"
                    }
                },
                edges = new object[] {
                    new {
                        id = "c0",
                        sourceNodeId = "__workflow_input__",
                        targetNodeId = "node1",
                        mappings = Array.Empty<object>()
                    },
                    new {
                        id = "conn1",
                        sourceNodeId = "node1",
                        targetNodeId = "node2",
                        mappings = Array.Empty<object>()
                    },
                    new {
                        id = "conn2",
                        sourceNodeId = "node2",
                        targetNodeId = "node3",
                        mappings = Array.Empty<object>()
                    }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await SeedWorkflowAsync(workflow);

        var failPlugin = Substitute.For<IWorkflowBlockPlugin>();
        failPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyDictionary<string, object?>>(new InvalidOperationException("Intentional failure")));

        var downstreamPlugin = Substitute.For<IWorkflowBlockPlugin>();
        downstreamPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["result"] = "should-not-execute" });

        var failFactory = Substitute.For<IWorkflowBlockFactory>();
        failFactory.BlockTypeId.Returns("fail-block");
        failFactory.DisplayName.Returns("Fail Block");
        failFactory.Create().Returns(failPlugin);

        var downstreamFactory = Substitute.For<IWorkflowBlockFactory>();
        downstreamFactory.BlockTypeId.Returns("downstream-block");
        downstreamFactory.DisplayName.Returns("Downstream Block");
        downstreamFactory.Create().Returns(downstreamPlugin);

        var registry = new WorkflowBlockRegistry([failFactory, downstreamFactory], [], true);
        var engine = CreateEngine(registry);

        var result = await engine.ExecuteAsync(workflow.Id, null, null);

        var log = _db.WorkflowStore().WorkflowExecutionLogs.Single();
        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded);

        await downstreamPlugin.DidNotReceive().ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_error_policy_applies_after_retry_exhaustion()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);

        var defaultOutput = JsonSerializer.Serialize(new { Fallback = "value" });
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[] {
                    new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                    new {
                        id = "node1",
                        blockTypeId = "fail-block",
                        configuration = new {
                            retryEnabled = true,
                            retryCount = 3,
                            retryBackoffSeconds = 0.01
                        },
                        errorPolicy = new {
                            policy = "ContinueWithDefault",
                            defaultOutputJson = defaultOutput
                        }
                    }
                },
                edges = new[] {
                    new {
                        id = "c0",
                        sourceNodeId = "__workflow_input__",
                        targetNodeId = "node1",
                        mappings = Array.Empty<object>()
                    }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await SeedWorkflowAsync(workflow);

        var callCount = 0;
        var blockPlugin = Substitute.For<IWorkflowBlockPlugin>();
        blockPlugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>())
            .Returns(x =>
            {
                callCount++;
                return Task.FromException<IReadOnlyDictionary<string, object?>>(new HttpRequestException("Always fails"));
            });

        var blockFactory = Substitute.For<IWorkflowBlockFactory>();
        blockFactory.BlockTypeId.Returns("fail-block");
        blockFactory.DisplayName.Returns("Fail Block");
        blockFactory.Outputs.Returns([new BlockPortDefinition("Fallback", "Fallback", PortValueType.String, false)]);
        blockFactory.Create().Returns(blockPlugin);

        var registry = new WorkflowBlockRegistry([blockFactory], [], true);
        var engine = CreateEngine(registry);

        var result = await engine.ExecuteAsync(workflow.Id, null, null);

        var log = _db.WorkflowStore().WorkflowExecutionLogs.Single();
        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded);

        await blockPlugin.Received(4).ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(), Arg.Any<CancellationToken>());
    }
}
