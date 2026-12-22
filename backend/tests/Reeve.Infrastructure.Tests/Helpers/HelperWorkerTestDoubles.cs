using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Helpers;
using Reeve.Cluster;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Helpers;

internal sealed class ServingReplicaPhase : IReplicaPhase
{
    public ReplicaPhase Current => ReplicaPhase.Serving;
    public Task<ReplicaPhase> WaitForChangeAsync(ReplicaPhase seen, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

internal static class HelperWorkerTestGraphs
{
    public static HelperGraphs Empty(ISystemClock clock, IHelperEvaluationQueue queue) => WithHelpers(clock, queue).Graphs;

    public static (HelperGraphs Graphs, FakeConfigView<HelperState> Helpers) WithHelpers(
        ISystemClock clock, IHelperEvaluationQueue queue, params (Guid Id, string Name, string[] Keys)[] helpers)
    {
        var view = new FakeConfigView<HelperState>(StateOf(helpers));
        return (new HelperGraphs(view, new FakeConfigView<DeviceState>(DeviceState.Load([], 1, 0)), queue, clock, NullLogger<HelperGraphs>.Instance), view);
    }

    public static HelperState StateOf(params (Guid Id, string Name, string[] Keys)[] helpers) =>
        HelperState.Load(
            helpers.Select(helper => new HelperRow(helper.Id, helper.Name, null)).ToArray(),
            helpers.SelectMany(helper => helper.Keys.Select(key => (helper.Id, key))).ToArray());
}
