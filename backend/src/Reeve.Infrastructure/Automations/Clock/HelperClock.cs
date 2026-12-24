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

    public Task<bool> RequestClockDependentsAsync() => RequestAsync(graph => graph.ClockDependents);

    public Task<bool> RequestAllWithDependenciesAsync() => RequestAsync(graph => graph.Dependents);

    private async Task<bool> RequestAsync(Func<HelperGraph, IReadOnlySet<Guid>> select)
    {
        if (graphs.TryGet() is not { } graph)
        {
            return false;
        }

        var reached = await Task.WhenAll(select(graph).Select(requests.RequestAsync));
        return Array.TrueForAll(reached, isReached => isReached);
    }
}
