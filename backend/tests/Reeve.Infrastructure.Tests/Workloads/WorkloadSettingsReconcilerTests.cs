using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Infrastructure.Workloads.Reconciling;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadSettingsReconcilerTests
{
    private readonly IWorkloadSettingsRefresh refresh = Substitute.For<IWorkloadSettingsRefresh>();
    private readonly IWorkloadOrchestratorSettingsChanges changes = Substitute.For<IWorkloadOrchestratorSettingsChanges>();
    private readonly List<string> order = [];

    private WorkloadSettingsReconciler Reconciler()
    {
        refresh.RefreshAsync(Arg.Any<CancellationToken>()).Returns(_ => { order.Add("refresh"); return Task.CompletedTask; });
        changes.ChangedAsync(Arg.Any<CancellationToken>()).Returns(_ => { order.Add("changed"); return Task.CompletedTask; });
        return new WorkloadSettingsReconciler(refresh, changes);
    }

    [Fact]
    public async Task Deferred_work_refreshes_the_served_document_then_tells_the_library()
    {
        await Reconciler().ResultOf(new WorkloadSettingsState(1)).Deferred!(null!, CancellationToken.None);

        order.Should().Equal("refresh", "changed");
    }
}
