using Microsoft.Extensions.Options;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;

namespace Reeve.Infrastructure.Automations.Clock;

internal sealed class HelperClock(
    HelperGraphView view,
    IConfigActionRunner runner,
    IHelperEvaluationQueue queue,
    IOptions<HelpersOptions> options,
    TimeProvider time)
{
    public TimeSpan Interval => options.Value.TimeTickInterval;

    public Task<bool> EnqueueClockDependentsAsync(CancellationToken cancellationToken) =>
        EnqueueAsync(graph => graph.ClockDependents, cancellationToken);

    public Task<bool> EnqueueAllWithDependenciesAsync(CancellationToken cancellationToken) =>
        EnqueueAsync(graph => graph.Dependents, cancellationToken);

    private async Task<bool> EnqueueAsync(Func<HelperGraph, IReadOnlySet<Guid>> select, CancellationToken cancellationToken)
    {
        var enqueued = false;
        await runner.TryRunAsync(
            _ =>
            {
                if (view.TryGet() is not { } graph)
                {
                    return Task.CompletedTask;
                }

                var now = time.GetUtcNow();
                foreach (var helperId in select(graph))
                {
                    queue.Enqueue(new HelperEvaluationRequest(helperId, HelperTriggerSource.Time, now));
                }

                enqueued = true;
                return Task.CompletedTask;
            },
            cancellationToken);
        return enqueued;
    }
}
