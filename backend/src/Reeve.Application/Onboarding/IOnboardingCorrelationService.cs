namespace Reeve.Application.Onboarding;

public interface IOnboardingCorrelationService
{
    Task CorrelateDeviceAsync(Guid pluginInstanceId, string deviceExternalId, string deviceRef, CancellationToken cancellationToken = default);

    Task CorrelateCommissionedNodeAsync(Guid pluginInstanceId, string nodeId, CancellationToken cancellationToken = default);
}
