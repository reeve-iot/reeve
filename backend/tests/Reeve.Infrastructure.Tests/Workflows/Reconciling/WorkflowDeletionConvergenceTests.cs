using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Workflows.Reconciling;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Reconciling;

public sealed class WorkflowDeletionConvergenceTests
{
    private readonly Coordinators coordinators = new();
    private readonly DeleteAudit audit = new();
    private readonly AutomationTriggerReloader reloader = new();
    private readonly WorkflowDeletionConvergence convergence;

    public WorkflowDeletionConvergenceTests() => convergence = new WorkflowDeletionConvergence(coordinators, audit, reloader);

    [Fact]
    public async Task Forgets_every_gone_workflow_and_no_other()
    {
        var goneA = Guid.NewGuid();
        var goneB = Guid.NewGuid();

        await convergence.RunAsync([goneA, goneB]);

        coordinators.Forgotten.Should().Equal(goneA, goneB);
    }

    [Fact]
    public async Task Audits_each_cancelled_run_under_the_deleter_the_delete_audit_names()
    {
        var workflowId = Guid.NewGuid();
        var deleter = Guid.NewGuid();
        var runs = new[] { Guid.NewGuid(), Guid.NewGuid() };
        coordinators.Runs[workflowId] = runs;
        audit.Deleter = deleter;

        await convergence.RunAsync([workflowId]);

        audit.Lookups.Should().Equal(workflowId);
        var write = audit.Writes.Should().ContainSingle().Subject;
        write.WorkflowId.Should().Be(workflowId);
        write.DeletedBy.Should().Be(deleter);
        write.Runs.Should().Equal(runs);
    }

    [Fact]
    public async Task Writes_the_audit_with_no_actor_when_no_delete_audit_is_found()
    {
        var workflowId = Guid.NewGuid();
        coordinators.Runs[workflowId] = [Guid.NewGuid()];

        await convergence.RunAsync([workflowId]);

        audit.Writes.Single().DeletedBy.Should().BeNull();
    }

    [Fact]
    public async Task Looks_nothing_up_when_no_run_was_cancelled()
    {
        await convergence.RunAsync([Guid.NewGuid()]);

        audit.Lookups.Should().BeEmpty();
        audit.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task Wakes_both_lanes_even_when_nothing_is_gone()
    {
        using var first = reloader.SubscribeSyncRequests();
        using var second = reloader.SubscribeSyncRequests();

        await convergence.RunAsync([]);

        first.TryTake().Should().BeTrue();
        second.TryTake().Should().BeTrue();
    }

    private sealed class Coordinators : IWorkflowCoordinators
    {
        public List<Guid> Forgotten { get; } = [];
        public Dictionary<Guid, IReadOnlyList<Guid>> Runs { get; } = [];
        public IReadOnlyList<Guid> Forget(Guid workflowId)
        {
            Forgotten.Add(workflowId);
            return Runs.GetValueOrDefault(workflowId, []);
        }
    }

    private sealed class DeleteAudit : IWorkflowDeleteAudit
    {
        public Guid? Deleter { get; set; }
        public List<Guid> Lookups { get; } = [];
        public List<(Guid WorkflowId, Guid? DeletedBy, IReadOnlyList<Guid> Runs)> Writes { get; } = [];
        public Task<Guid?> FindDeleterAsync(Guid workflowId, CancellationToken cancellationToken)
        {
            Lookups.Add(workflowId);
            return Task.FromResult(Deleter);
        }
        public Task WriteCancelledRunsAsync(Guid workflowId, Guid? deletedBy, IReadOnlyList<Guid> runIds)
        {
            Writes.Add((workflowId, deletedBy, runIds));
            return Task.CompletedTask;
        }
    }
}
