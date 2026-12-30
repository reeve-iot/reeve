using Reeve.Application.Helpers;

namespace Reeve.Infrastructure.IntegrationTests;

internal sealed class NoOpHelperEvaluationRequests : IHelperEvaluationRequests
{
    public Task<bool> RequestAsync(Guid helperId) => Task.FromResult(true);

    public Task<bool> RequestAfterSwitchAsync(Guid helperId, Guid logicalDeviceId) => Task.FromResult(true);
}
