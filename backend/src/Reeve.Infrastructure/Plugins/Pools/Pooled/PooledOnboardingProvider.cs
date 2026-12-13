using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledOnboardingProvider(IPooledInstance owner) : IDeviceOnboardingProvider
{
    public string OnboardingKind => owner.Facts.OnboardingKind!;

    public string DisplayName => owner.Facts.OnboardingDisplayName!;

    public async Task<OnboardingContext> GetContextAsync(CancellationToken ct)
    {
        var answer = await owner.CallAsync(
            OnboardingTargets.Context,
            new InstanceRef(owner.InstanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.OnboardingContextWire,
            owner.Budgets.OnboardingContext,
            ct).ConfigureAwait(false);
        return OnboardingWireMapping.ToSdk(answer);
    }

    public async Task<CommissionResult> CompleteOnboardingAsync(OnboardingResult result, OnboardingContext context, CancellationToken ct)
    {
        var answer = await owner.CallAsync(
            OnboardingTargets.Complete,
            new OnboardingCompleteRequest(owner.InstanceId, OnboardingWireMapping.ToWire(result), OnboardingWireMapping.ToWire(context)),
            PoolPluginJson.Default.OnboardingCompleteRequest,
            PoolPluginJson.Default.CommissionResultWire,
            owner.Budgets.OnboardingCommission,
            ct).ConfigureAwait(false);
        return OnboardingWireMapping.ToSdk(answer) with { NodeId = PoolCallLimits.CutMessage(answer.NodeId), FabricId = PoolCallLimits.CutMessage(answer.FabricId) };
    }
}
