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

public sealed class WorkflowEngineResiliencePolicyTests : IDisposable
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly IServiceScope _scope = Substitute.For<IServiceScope>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();

    private readonly ReeveDbContext _db;

    public WorkflowEngineResiliencePolicyTests()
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

    private WorkflowEngine CreateEngine(
        WorkflowBlockRegistry registry, WorkflowOptions? options = null, TimeProvider? timeProvider = null) =>
        TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier,
            Options.Create(options ?? new WorkflowOptions()), timeProvider: timeProvider);

    private static Workflow OneNodeWorkflow(Guid userId, object? config)
    {
        var node = config is null
            ? (object)new
            {
                id = "node1",
                blockTypeId = "fail-block",
                errorPolicy = new { policy = "ContinueWithDefault", defaultOutputJson = "{}" }
            }
            : new
            {
                id = "node1",
                blockTypeId = "fail-block",
                configuration = config,
                errorPolicy = new { policy = "ContinueWithDefault", defaultOutputJson = "{}" }
            };

        return SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new[] { (object)new { id = "__workflow_input__", blockTypeId = "WorkflowInput" }, node },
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
    }

    private static (IWorkflowBlockPlugin Plugin, IWorkflowBlockFactory Factory) AlwaysThrows(Exception exception)
    {
        var plugin = Substitute.For<IWorkflowBlockPlugin>();
        plugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IReadOnlyDictionary<string, object?>>(exception));

        var factory = Substitute.For<IWorkflowBlockFactory>();
        factory.BlockTypeId.Returns("fail-block");
        factory.DisplayName.Returns("Fail Block");
        factory.Create().Returns(plugin);
        return (plugin, factory);
    }

    private async Task<int> AttemptsForAsync(
        object? config, Exception exception, bool blockIsIdempotent = true, WorkflowOptions? options = null)
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);
        var workflow = OneNodeWorkflow(userId, config);
        await SeedWorkflowAsync(workflow);

        var (plugin, factory) = AlwaysThrows(exception);
        factory.IsIdempotent.Returns(blockIsIdempotent);
        await CreateEngine(new WorkflowBlockRegistry([factory], [], true), options).ExecuteAsync(workflow.Id, null, null);

        return plugin.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IWorkflowBlockPlugin.ExecuteAsync));
    }

    [Fact]
    public async Task ExecuteAsync_retries_a_transient_exception_from_the_handled_set()
    {
        var attempts = await AttemptsForAsync(
            new { retryEnabled = true, retryCount = 3, retryBackoffSeconds = 0.01 },
            new HttpRequestException("transient"));

        attempts.Should().Be(4, "the handled set covers HttpRequestException, so 1 attempt plus 3 retries run");
    }

    [Fact]
    public async Task ExecuteAsync_does_not_retry_an_exception_outside_the_handled_set()
    {
        var attempts = await AttemptsForAsync(
            new { retryEnabled = true, retryCount = 3, retryBackoffSeconds = 0.01 },
            new InvalidOperationException("not transient"));

        attempts.Should().Be(1,
            "retry is an allow-list over transient exception types, so an unlisted one is not retried even with retry on");
    }

    [Fact]
    public async Task ExecuteAsync_retries_a_repeatable_block_when_the_node_declares_no_retry_config()
    {
        var attempts = await AttemptsForAsync(
            new { retryBackoffSeconds = 0.01 },
            new HttpRequestException("transient"));

        attempts.Should().Be(4,
            "a node that says nothing inherits its block's word, and this block says it may be repeated");
    }

    [Fact]
    public async Task ExecuteAsync_does_not_retry_a_block_that_never_said_it_may_be_repeated()
    {
        var attempts = await AttemptsForAsync(
            new { retryBackoffSeconds = 0.01 },
            new HttpRequestException("transient"),
            blockIsIdempotent: false);

        attempts.Should().Be(1,
            "repeating a block that never claimed it was safe to repeat is the failure this default exists to avoid");
    }

    [Fact]
    public async Task ExecuteAsync_retries_that_block_when_the_host_turned_the_rule_off()
    {
        var attempts = await AttemptsForAsync(
            new { retryBackoffSeconds = 0.01 },
            new HttpRequestException("transient"),
            blockIsIdempotent: false,
            options: new WorkflowOptions { Engine = new WorkflowEngineOptions { RetryOnlyIdempotentBlocks = false } });

        attempts.Should().Be(4, "with the rule off a silent node is retried whatever its block declares");
    }

    [Fact]
    public async Task ExecuteAsync_does_not_retry_when_the_node_disables_it()
    {
        var attempts = await AttemptsForAsync(
            new { retryEnabled = false, retryCount = 3, retryBackoffSeconds = 0.01 },
            new HttpRequestException("transient"));

        attempts.Should().Be(1, "retryEnabled:false suppresses the retry strategy regardless of retryCount");
    }

    [Fact]
    public async Task ExecuteAsync_does_not_retry_when_the_retry_count_is_zero()
    {
        var attempts = await AttemptsForAsync(
            new { retryEnabled = true, retryCount = 0, retryBackoffSeconds = 0.01 },
            new HttpRequestException("transient"));

        attempts.Should().Be(1, "a zero count suppresses the strategy as surely as disabling it does");
    }

    [Fact]
    public async Task ExecuteAsync_refuses_a_definition_whose_retry_count_is_not_a_number()
    {
        var run = async () => await AttemptsForAsync(
            new { retryEnabled = true, retryCount = "3", retryBackoffSeconds = 0.01 },
            new HttpRequestException("transient"));

        var thrown = await run.Should().ThrowAsync<WorkflowDoesNotCompileException>();
        thrown.Which.Diagnostics.Should().ContainSingle(d => d.RuleId == CompilationRules.ResilienceConfigInvalid)
            .Which.Message.Should().Contain("retryCount");
    }

    [Fact]
    public async Task ExecuteAsync_applies_the_node_timeout_to_each_attempt_separately()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);
        var workflow = OneNodeWorkflow(userId,
            new { timeoutSeconds = 1, retryEnabled = true, retryCount = 1, retryBackoffSeconds = 0.01 });
        await SeedWorkflowAsync(workflow);

        var attemptsSoFar = 0;
        var plugin = Substitute.For<IWorkflowBlockPlugin>();
        plugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(),
                Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                if (Interlocked.Increment(ref attemptsSoFar) == 1)
                    await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                return (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>();
            });

        var factory = Substitute.For<IWorkflowBlockFactory>();
        factory.BlockTypeId.Returns("fail-block");
        factory.DisplayName.Returns("Fail Block");
        factory.Create().Returns(plugin);

        var clock = new ParkingClock();
        var run = CreateEngine(new WorkflowBlockRegistry([factory], [], true), timeProvider: clock)
            .ExecuteAsync(workflow.Id, null, null);
        await clock.UntilParkedAsync(1);
        await clock.AdvanceUntilAsync(run, TimeSpan.FromSeconds(1));

        var attempts = plugin.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IWorkflowBlockPlugin.ExecuteAsync));
        attempts.Should().Be(2,
            "the timeout wraps each attempt rather than the whole node, and a timed-out attempt is itself retryable");
    }

    [Fact]
    public async Task ExecuteAsync_carries_a_passthrough_input_the_block_never_produced()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                    new
                    {
                        id = "node1",
                        blockTypeId = "producer-block",
                        configuration = new { Carried = "from-input" },
                        passthrough = new[] { "Carried" }
                    },
                    new { id = "node2", blockTypeId = "consumer-block" }
                },
                edges = new object[]
                {
                    new
                    {
                        id = "c0",
                        sourceNodeId = "__workflow_input__",
                        targetNodeId = "node1",
                        mappings = Array.Empty<object>()
                    },
                    new
                    {
                        id = "c1",
                        sourceNodeId = "node1",
                        targetNodeId = "node2",
                        mappings = new Dictionary<string, object> { ["Observed"] = new { type = "direct", sourceOutputName = "Carried" } }
                    }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await SeedWorkflowAsync(workflow);

        var producer = Substitute.For<IWorkflowBlockPlugin>();
        producer.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(),
                Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["Unrelated"] = "whatever" });

        var consumer = Substitute.For<IWorkflowBlockPlugin>();
        consumer.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(),
                Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?>());

        var producerFactory = Substitute.For<IWorkflowBlockFactory>();
        producerFactory.BlockTypeId.Returns("producer-block");
        producerFactory.DisplayName.Returns("Producer Block");
        producerFactory.Create().Returns(producer);

        var consumerFactory = Substitute.For<IWorkflowBlockFactory>();
        consumerFactory.BlockTypeId.Returns("consumer-block");
        consumerFactory.DisplayName.Returns("Consumer Block");
        consumerFactory.Inputs.Returns([new BlockPortDefinition("Observed", "Observed", PortValueType.String, false)]);
        consumerFactory.Create().Returns(consumer);

        await CreateEngine(new WorkflowBlockRegistry([producerFactory, consumerFactory], [], true))
            .ExecuteAsync(workflow.Id, null, null);

        var inputs = (IReadOnlyDictionary<string, object?>)consumer.ReceivedCalls().Last().GetArguments()[0]!;
        inputs["Observed"].Should().Be("from-input",
            "a passthrough name the block did not return is filled from that block\'s own inputs");
    }

    [Fact]
    public async Task ExecuteAsync_lets_a_block_output_win_over_a_passthrough_input_of_the_same_name()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                    new
                    {
                        id = "node1",
                        blockTypeId = "producer-block",
                        configuration = new { Shared = "from-input" },
                        passthrough = new[] { "Shared" }
                    },
                    new { id = "node2", blockTypeId = "consumer-block" }
                },
                edges = new object[]
                {
                    new
                    {
                        id = "c0",
                        sourceNodeId = "__workflow_input__",
                        targetNodeId = "node1",
                        mappings = Array.Empty<object>()
                    },
                    new
                    {
                        id = "c1",
                        sourceNodeId = "node1",
                        targetNodeId = "node2",
                        mappings = new Dictionary<string, object> { ["Observed"] = new { type = "direct", sourceOutputName = "Shared" } }
                    }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);
        await SeedWorkflowAsync(workflow);

        var producer = Substitute.For<IWorkflowBlockPlugin>();
        producer.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(),
                Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["Shared"] = "from-output" });

        var consumer = Substitute.For<IWorkflowBlockPlugin>();
        consumer.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(),
                Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?>());

        var producerFactory = Substitute.For<IWorkflowBlockFactory>();
        producerFactory.BlockTypeId.Returns("producer-block");
        producerFactory.DisplayName.Returns("Producer Block");
        producerFactory.Create().Returns(producer);

        var consumerFactory = Substitute.For<IWorkflowBlockFactory>();
        consumerFactory.BlockTypeId.Returns("consumer-block");
        consumerFactory.DisplayName.Returns("Consumer Block");
        consumerFactory.Inputs.Returns([new BlockPortDefinition("Observed", "Observed", PortValueType.String, false)]);
        consumerFactory.Create().Returns(consumer);

        await CreateEngine(new WorkflowBlockRegistry([producerFactory, consumerFactory], [], true))
            .ExecuteAsync(workflow.Id, null, null);

        var inputs = (IReadOnlyDictionary<string, object?>)consumer.ReceivedCalls().Last().GetArguments()[0]!;
        inputs["Observed"].Should().Be("from-output",
            "passthrough fills gaps in the output map, it does not overwrite what the block returned");
    }
}
