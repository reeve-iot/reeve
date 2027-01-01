using Microsoft.Extensions.Options;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Workflows.Waking;

namespace Reeve.Infrastructure.Automations.Clock;

internal sealed class HelperClock(
    HelperGraphs graphs,
    IHelperEvaluationRequests requests,
    IOptions<HelpersOptions> options,
    IConfigView<HelperState> helpers,
    IHelperWaitingRuns waitingRuns)
{
    public TimeSpan Interval => options.Value.TimeTickInterval;

    public Task<bool> RequestClockDependentsAsync(CancellationToken cancellationToken) =>
        RequestAsync(graph => graph.ClockDependents, cancellationToken);

    public async Task<bool> RefreshAllAsync(CancellationToken cancellationToken)
    {
        if (!await RequestAsync(graph => graph.Dependents, cancellationToken))
        {
            return false;
        }

        await waitingRuns.AskAsync(helpers.TryGet()!.Helpers.Keys, cancellationToken);
        return true;
    }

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
