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

    public Task<bool> RequestClockDependentsAsync(CancellationToken cancellationToken) =>
        RequestAsync(graph => graph.ClockDependents, cancellationToken);

    public Task<bool> RequestAllWithDependenciesAsync(CancellationToken cancellationToken) =>
        RequestAsync(graph => graph.Dependents, cancellationToken);

    private async Task<bool> RequestAsync(Func<HelperGraph, IReadOnlySet<Guid>> select, CancellationToken cancellationToken)
    {
        if (graphs.TryGet() is not { } graph)
        {
            return false;
        }

        var reached = await Task.WhenAll(select(graph).Select(helperId => requests.RequestAsync(helperId))).WaitAsync(cancellationToken);
        return Array.TrueForAll(reached, isReached => isReached);
    }
}
