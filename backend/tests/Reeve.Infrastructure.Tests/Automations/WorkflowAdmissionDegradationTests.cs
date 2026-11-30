using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Tests.Plugins;
using ReeveWorkflow.Core.Hosting;
using Xunit;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowAdmissionDegradationTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly TestWorkflowMetrics _metrics = TestDomainMetrics.CreateWorkflowMetrics();

    private WorkflowRunCoordinator Degraded(WorkflowMode mode, int maxConcurrent) =>
        new(Guid.NewGuid(), mode, maxConcurrent, 0, WorkflowOverflowBehavior.Drop, _metrics);

    [Theory]
    [InlineData(WorkflowMode.Single, 1)]
    [InlineData(WorkflowMode.Parallel, 1)]
    [InlineData(WorkflowMode.Parallel, 3)]
    [InlineData(WorkflowMode.Queued, 2)]
    public async Task TheDeclaredBudgetIsTheCeilingWithNoClusterDependencyAtAll(WorkflowMode mode, int budget)
    {
        using var coordinator = Degraded(mode, budget);
        var leases = new List<WorkflowRunLease>();

        for (var i = 0; i < budget; i++)
        {
            var admitted = await coordinator.AcquireAsync(CancellationToken.None);
            admitted.Lease.Should().NotBeNull($"attempt {i + 1} is within the budget of {budget}");
            leases.Add(admitted.Lease!);
        }

        var overBudget = await coordinator.AcquireAsync(CancellationToken.None);

        overBudget.Lease.Should().BeNull(
            $"a {mode} workflow with a budget of {budget} must refuse attempt {budget + 1} even when nothing " +
            "cluster-wide is configured — degrading to unlimited would run the workflow oftener than it declares");
        overBudget.Outcome.Should().BeOneOf(
            WorkflowAdmissionOutcomes.Skipped, WorkflowAdmissionOutcomes.Dropped);

        foreach (var lease in leases)
            lease.Dispose();
    }

    [Fact]
    public async Task RestartSupersedesRatherThanOverlappingWithNoClusterDependencyAtAll()
    {
        using var coordinator = Degraded(WorkflowMode.Restart, 1);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();

        var superseding = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => first.Lease!.Token.IsCancellationRequested, Patience);
        first.Lease!.Dispose();

        var decision = await superseding.WaitAsync(Patience);
        decision.Outcome.Should().Be(WorkflowAdmissionOutcomes.Restarted);
        decision.Lease.Should().NotBeNull();
        decision.Lease!.Dispose();
    }

    [Fact]
    public async Task ReleasingALeaseReturnsTheSlot()
    {
        using var coordinator = Degraded(WorkflowMode.Single, 1);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();
        (await coordinator.AcquireAsync(CancellationToken.None)).Lease.Should().BeNull();

        first.Lease!.Dispose();

        var second = await coordinator.AcquireAsync(CancellationToken.None);
        second.Lease.Should().NotBeNull();
        second.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);
        second.Lease!.Dispose();
    }

    public void Dispose() => _metrics.Dispose();
}
