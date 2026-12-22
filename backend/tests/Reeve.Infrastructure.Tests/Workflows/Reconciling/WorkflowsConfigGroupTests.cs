using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Tests.Configuration.Live;
using Reeve.Infrastructure.Workflows.Reconciling;

namespace Reeve.Infrastructure.Tests.Workflows.Reconciling;

public sealed class WorkflowsConfigGroupTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_removed_workflow_is_passed_on_once()
    {
        var (firstGone, thenGone) = (Guid.NewGuid(), Guid.NewGuid());
        var coordinators = new Coordinators();
        var reloader = new AutomationTriggerReloader();
        using var lane = reloader.SubscribeSyncRequests();
        await using var reaction = await RunningConfigReaction<WorkflowState>.StartAsync(
            WorkflowState.Build([firstGone, thenGone]),
            services => services
                .AddSingleton(new WorkflowDeletionConvergence(coordinators, Substitute.For<IWorkflowDeleteAudit>(), reloader))
                .AddWorkflowsConfigGroup());
        (await lane.WaitAsync(HangGuard, CancellationToken.None)).Should().BeTrue();

        reaction.View.Set(WorkflowState.Build([thenGone]));
        (await coordinators.Forgotten.NextAsync()).Should().Be(firstGone);
        reaction.View.Set(WorkflowState.Build([]));

        (await coordinators.Forgotten.NextAsync()).Should().Be(thenGone);
    }

    private sealed class Coordinators : IWorkflowCoordinators
    {
        public Channel<Guid> Forgotten { get; } = Channel.CreateUnbounded<Guid>();

        public IReadOnlyList<Guid> Forget(Guid workflowId)
        {
            Forgotten.Writer.TryWrite(workflowId);
            return [];
        }
    }
}
