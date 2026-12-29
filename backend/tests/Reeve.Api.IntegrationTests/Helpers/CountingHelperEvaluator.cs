using System.Collections.Concurrent;
using Reeve.Infrastructure.Helpers;

namespace Reeve.Api.IntegrationTests.Helpers;

internal sealed class CountingHelperEvaluator(HelperEvaluator inner) : IHelperEvaluator
{
    private readonly ConcurrentDictionary<Guid, int> ended = new();

    public int EndedFor(Guid helperId) => ended.GetValueOrDefault(helperId);

    public async Task<HelperEvaluation> EvaluateAsync(HelperDefinition helper, CancellationToken cancellationToken)
    {
        try
        {
            return await inner.EvaluateAsync(helper, cancellationToken);
        }
        finally
        {
            ended.AddOrUpdate(helper.Id, 1, (_, count) => count + 1);
        }
    }
}
