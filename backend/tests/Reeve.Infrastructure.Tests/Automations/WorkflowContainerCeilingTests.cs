using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowContainerCeilingTests : IDisposable
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly IServiceScope _scope = Substitute.For<IServiceScope>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();
    private readonly ReeveDbContext _db;

    public WorkflowContainerCeilingTests()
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

    [Fact]
    public async Task The_configured_ceiling_reaches_a_container_that_names_no_timeout_of_its_own()
    {
        var ran = await RunSlowContainerAsync(ceilingSeconds: 1);

        ran.Should().BeFalse("the container took two seconds and the host allows one");
    }

    [Fact]
    public async Task With_no_ceiling_configured_nothing_cuts_the_container_off()
    {
        var ran = await RunSlowContainerAsync(ceilingSeconds: null);

        ran.Should().BeTrue("no ceiling was asked for, so the container runs on the run's own deadline");
    }

    [Fact]
    public void No_ceiling_is_the_default()
        => new WorkflowOptions().Engine.ContainerTimeoutSeconds.Should().BeNull(
            "the engine cannot size a container's body and Reeve does not guess one for it");

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(86_401)]
    public void A_ceiling_outside_the_range_is_refused_by_the_option_itself(int seconds)
    {
        var build = () => new Reeve.Infrastructure.Configuration.WorkflowEngineOptions
        {
            ContainerTimeoutSeconds = seconds
        };

        build.Should().Throw<ArgumentOutOfRangeException>()
            .WithMessage("*Workflow:Engine:ContainerTimeoutSeconds*");
    }

    private async Task<bool> RunSlowContainerAsync(int? ceilingSeconds)
    {
        var clock = new FakeTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var userId = Guid.NewGuid();
        SeedUser(userId);
        var workflow = ContainerWorkflow(userId);
        await SeedWorkflowAsync(workflow);

        var finished = false;
        var plugin = Substitute.For<IWorkflowBlockPlugin>();
        plugin.ExecuteAsync(Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<WorkflowBlockContext>(),
                Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var body = Task.Delay(TimeSpan.FromSeconds(2), clock, call.Arg<CancellationToken>());
                entered.TrySetResult();
                await body;
                finished = true;
                return (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>();
            });

        var factory = Substitute.For<IWorkflowBlockFactory>();
        factory.BlockTypeId.Returns("slow-container");
        factory.DisplayName.Returns("Slow Container");
        factory.SubCanvasNames.Returns(new[] { "Body" });
        factory.Create().Returns(plugin);

        var engine = TestWorkflowEngine.Create(
            _scopeFactory, new WorkflowBlockRegistry([factory], [], true), _loggerFactory, TestDomainMetrics.Create(),
            _notifier,
            Options.Create(new WorkflowOptions
            {
                Engine = new Reeve.Infrastructure.Configuration.WorkflowEngineOptions { ContainerTimeoutSeconds = ceilingSeconds }
            }),
            timeProvider: clock);

        var run = engine.ExecuteAsync(workflow.Id, null, null);
        await Task.WhenAny(entered.Task, run).WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(2));
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        return finished;
    }

    private static Workflow ContainerWorkflow(Guid userId) => SeededWorkflow.New(
        Guid.NewGuid(), "Container", null,
        JsonSerializer.Serialize(new
        {
            nodes = new[]
            {
                (object)new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                new
                {
                    id = "node1",
                    blockTypeId = "slow-container",
                    configuration = new { retryEnabled = false },
                    errorPolicy = new { policy = "ContinueWithDefault", defaultOutputJson = "{}" }
                }
            },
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
}
