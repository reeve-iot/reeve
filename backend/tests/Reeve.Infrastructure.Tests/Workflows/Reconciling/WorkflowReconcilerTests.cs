using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Infrastructure.Workflows.Reconciling;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Reconciling;

public sealed class WorkflowReconcilerTests
{
    [Fact]
    public async Task The_deferred_work_forgets_the_workflows_the_previous_state_had_even_when_superseded()
    {
        var gone = Guid.NewGuid();
        var coordinators = new Coordinators();
        var reloader = new AutomationTriggerReloader();
        var convergence = new WorkflowDeletionConvergence(coordinators, new DeleteAudit(), reloader);
        using var provider = new ServiceCollection().AddSingleton(convergence).BuildServiceProvider();
        var reconciler = new WorkflowReconciler(
            new ReconcileDbContextFactory(Options.Create(new ClusterOptions()), Substitute.For<IServiceProvider>()), provider);
        var previous = WorkflowState.Build([gone]);
        var current = WorkflowState.Build([]);
        var generation = new FakeGenerationStore().Publish((WorkflowReconciler.Type, current));

        await reconciler.ResultOf(current, previous).Deferred!(generation, new CancellationToken(canceled: true));

        coordinators.Forgotten.Should().Equal(gone);
    }

    private sealed class Coordinators : IWorkflowCoordinators
    {
        public List<Guid> Forgotten { get; } = [];
        public IReadOnlyList<Guid> Forget(Guid workflowId)
        {
            Forgotten.Add(workflowId);
            return [];
        }
    }

    private sealed class DeleteAudit : IWorkflowDeleteAudit
    {
        public Task<Guid?> FindDeleterAsync(Guid workflowId, CancellationToken cancellationToken) => Task.FromResult<Guid?>(null);
        public Task WriteCancelledRunsAsync(Guid workflowId, Guid? deletedBy, IReadOnlyList<Guid> runIds) => Task.CompletedTask;
    }
}
