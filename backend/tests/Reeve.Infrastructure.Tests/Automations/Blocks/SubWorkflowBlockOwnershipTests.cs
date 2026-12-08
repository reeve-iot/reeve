using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class SubWorkflowBlockOwnershipTests
{
    private static readonly Guid Owner = Guid.NewGuid();

    [Fact]
    public async Task ExecuteAsync_checks_the_child_against_the_owner_of_the_running_workflow()
    {
        var child = Guid.NewGuid();
        var (workflows, engine, context) = Arrange();

        await new AuthorizingSubWorkflowBlock().ExecuteAsync(Inputs(child), context, CancellationToken.None);

        await workflows.Received(1).GetWorkflowAsync(Owner, child, Arg.Any<CancellationToken>());
        await engine.Received(1).ExecuteAsync(child, Arg.Any<ReeveWorkflow.Abstractions.WorkflowFire?>(),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_does_not_run_a_child_the_owner_of_the_running_workflow_cannot_open()
    {
        var child = Guid.NewGuid();
        var (workflows, engine, context) = Arrange();
        workflows.GetWorkflowAsync(Owner, child, Arg.Any<CancellationToken>())
            .ThrowsAsync(new WorkflowNotFoundException(child));

        var act = () => new AuthorizingSubWorkflowBlock().ExecuteAsync(Inputs(child), context, CancellationToken.None);

        await act.Should().ThrowAsync<WorkflowNotFoundException>();
        await engine.DidNotReceive().ExecuteAsync(Arg.Any<Guid>(), Arg.Any<ReeveWorkflow.Abstractions.WorkflowFire?>(),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_refuses_an_unopenable_child_before_reporting_on_the_pinned_version_manifest()
    {
        var child = Guid.NewGuid();
        var (workflows, _, context) = Arrange();
        workflows.GetWorkflowAsync(Owner, child, Arg.Any<CancellationToken>())
            .ThrowsAsync(new WorkflowNotFoundException(child));

        var manifest = new Dictionary<Guid, Guid> { [Guid.NewGuid()] = Guid.NewGuid() };
        var act = async () =>
        {
            using (WorkflowVersionPinScope.Push(manifest))
                await new AuthorizingSubWorkflowBlock().ExecuteAsync(Inputs(child), context, CancellationToken.None);
        };

        await act.Should().ThrowAsync<WorkflowNotFoundException>();
    }

    private static Dictionary<string, object?> Inputs(Guid workflowId) =>
        new() { ["WorkflowId"] = workflowId.ToString() };

    private static (IWorkflowService Workflows, IWorkflowEngine Engine, WorkflowBlockContext Context) Arrange()
    {
        var workflows = Substitute.For<IWorkflowService>();
        var engine = Substitute.For<IWorkflowEngine>();
        var services = new ServiceCollection()
            .AddSingleton(workflows)
            .AddSingleton(engine)
            .AddSingleton(TestWorkflowEnabledGate.AllEnabled)
            .BuildServiceProvider();

        return (workflows, engine, new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Owner,
            Logger = NullLogger.Instance,
            Services = services,
        });
    }
}
