using System.Collections.Concurrent;
using Reeve.Infrastructure.Helpers;

namespace Reeve.Api.IntegrationTests.Helpers;

internal sealed class CountingHelperEvaluator(HelperEvaluator inner) : IHelperEvaluator
{
    private readonly ConcurrentDictionary<Guid, int> ended = new();

    public int EndedFor(Guid helperId) => ended.GetValueOrDefault(helperId);

    public async Task<TimeSpan> EvaluateAsync(Guid helperId, CancellationToken cancellationToken)
    {
        try
        {
            return await inner.EvaluateAsync(helperId, cancellationToken);
        }
        finally
        {
            ended.AddOrUpdate(helperId, 1, (_, count) => count + 1);
        }
    }
}
