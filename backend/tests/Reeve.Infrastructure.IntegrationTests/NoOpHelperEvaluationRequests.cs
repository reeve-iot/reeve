using Reeve.Application.Helpers;

namespace Reeve.Infrastructure.IntegrationTests;

internal sealed class NoOpHelperEvaluationRequests : IHelperEvaluationRequests
{
    public Task<bool> RequestAsync(Guid helperId) => Task.FromResult(true);
}
