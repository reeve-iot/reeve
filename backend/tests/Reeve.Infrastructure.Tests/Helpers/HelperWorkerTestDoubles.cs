using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Tests.Helpers;

internal sealed class InlineConfigActionRunner : IConfigActionRunner
{
    public async Task<bool> TryRunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        await action(cancellationToken);
        return true;
    }
}

internal sealed class ServingReplicaPhase : IReplicaPhase
{
    public ReplicaPhase Current => ReplicaPhase.Serving;
    public Task<ReplicaPhase> WaitForChangeAsync(ReplicaPhase seen, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

internal static class HelperWorkerTestGraphs
{
    public static HelperGraphView Empty(ISystemClock clock, IHelperEvaluationQueue queue)
    {
        var store = new FakeGenerationStore();
        store.Publish(
            (HelperReconciler.Type, HelperState.Load([], [])),
            (DeviceReconciler.Type, DeviceState.Load([], 1, 0)));
        return View(store, clock, queue);
    }

    public static HelperGraphView View(FakeGenerationStore store, ISystemClock clock, IHelperEvaluationQueue queue)
        => new(store, new HelperGraphs(queue, clock, NullLogger<HelperGraphs>.Instance));

    public static (HelperGraphView View, FakeGenerationStore Store) WithHelpers(
        ISystemClock clock, IHelperEvaluationQueue queue, params (Guid Id, string Name, string[] Keys)[] helpers)
    {
        var store = new FakeGenerationStore();
        Publish(store, helpers);
        return (View(store, clock, queue), store);
    }

    public static void Publish(FakeGenerationStore store, params (Guid Id, string Name, string[] Keys)[] helpers)
    {
        var rows = helpers.Select(helper => new HelperRow(helper.Id, helper.Name, null)).ToArray();
        var keys = helpers.SelectMany(helper => helper.Keys.Select(key => (helper.Id, key))).ToArray();
        store.Publish(
            (HelperReconciler.Type, HelperState.Load(rows, keys)),
            (DeviceReconciler.Type, DeviceState.Load([], 1, 0)));
    }
}
