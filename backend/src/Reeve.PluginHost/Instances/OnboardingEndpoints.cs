using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class OnboardingEndpoints : IPoolInstanceEndpoints
{
    public void Register(IPoolHandlers handlers, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        handlers.Handle(
            OnboardingTargets.Context,
            json.InstanceRef,
            json.OnboardingContextWire,
            async (request, _, cancellationToken) =>
            {
                var provider = instances.ContractOf<IDeviceOnboardingProvider>(request.InstanceId);
                return await instances.InvokePluginAsync(
                    request.InstanceId,
                    async token => OnboardingWireMapping.ToWire(await provider.GetContextAsync(token).ConfigureAwait(false)),
                    cancellationToken).ConfigureAwait(false);
            });
        handlers.Handle(
            OnboardingTargets.Complete,
            json.OnboardingCompleteRequest,
            json.CommissionResultWire,
            async (request, _, cancellationToken) =>
            {
                var provider = instances.ContractOf<IDeviceOnboardingProvider>(request.InstanceId);
                return await instances.InvokePluginAsync(
                    request.InstanceId,
                    async token =>
                    {
                        var result = await provider.CompleteOnboardingAsync(OnboardingWireMapping.ToSdk(request.Result), OnboardingWireMapping.ToSdk(request.Context), token).ConfigureAwait(false);
                        return OnboardingWireMapping.ToWire(result);
                    },
                    cancellationToken).ConfigureAwait(false);
            });
    }
}
