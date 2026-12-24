using Microsoft.Extensions.Options;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;

namespace Reeve.Infrastructure.Automations.Clock;

internal sealed class HelperClock(
    HelperGraphs graphs,
    IHelperEvaluationRequests requests,
    IOptions<HelpersOptions> options)
{
    public TimeSpan Interval => options.Value.TimeTickInterval;

    public bool RequestClockDependents() => Request(graph => graph.ClockDependents);

    public bool RequestAllWithDependencies() => Request(graph => graph.Dependents);

    private bool Request(Func<HelperGraph, IReadOnlySet<Guid>> select)
    {
        if (graphs.TryGet() is not { } graph)
        {
            return false;
        }

        foreach (var helperId in select(graph))
        {
            requests.Request(helperId);
        }

        return true;
    }
}
