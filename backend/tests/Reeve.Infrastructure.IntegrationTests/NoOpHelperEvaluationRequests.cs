using Reeve.Application.Helpers;

namespace Reeve.Infrastructure.IntegrationTests;

internal sealed class NoOpHelperEvaluationRequests : IHelperEvaluationRequests
{
    public void Request(Guid helperId)
    {
    }
}
