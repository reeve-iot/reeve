using Microsoft.Extensions.Options;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;

namespace Reeve.Infrastructure.Automations.Clock;

internal sealed class HelperClock(
    HelperGraphs graphs,
    IHelperEvaluationQueue queue,
    IOptions<HelpersOptions> options,
    TimeProvider time)
{
    public TimeSpan Interval => options.Value.TimeTickInterval;

    public bool EnqueueClockDependents() => Enqueue(graph => graph.ClockDependents);

    public bool EnqueueAllWithDependencies() => Enqueue(graph => graph.Dependents);

    private bool Enqueue(Func<HelperGraph, IReadOnlySet<Guid>> select)
    {
        if (graphs.TryGet() is not { } graph)
        {
            return false;
        }

        var now = time.GetUtcNow();
        foreach (var helperId in select(graph))
        {
            queue.Enqueue(new HelperEvaluationRequest(helperId, HelperTriggerSource.Time, now));
        }

        return true;
    }
}
