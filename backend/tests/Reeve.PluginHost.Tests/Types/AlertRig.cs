using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Types;

internal static class AlertRig
{
    public const string Behavior = "PluginForPool.PoolSubscriberBehaviorAlertSubscriber";
    public const string Needy = "PluginForPool.PoolSubscriberNeedyAlertSubscriber";
    public const string Attributed = "PluginForPool.PoolSubscriberAttributedAlertSubscriber";
    public const string Throwing = "PluginForPool.PoolSubscriberThrowingConstructorAlertSubscriber";
    public const string ActivatorThrowing = "PluginForPool.PoolSubscriberActivatorThrowingAlertSubscriber";
    public const string AsyncDisposable = "PluginForPool.PoolSubscriberAsyncDisposableAlertSubscriber";
    public const string BlockingDispose = "PluginForPool.PoolSubscriberBlockingDisposeAlertSubscriber";
    public const string Disposable = "PluginForPool.PoolSubscriberDisposableAlertSubscriber";

    public static RepairsIssueRaisedEvent Alert(string code, string message = "message", string? fixHint = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), code, "Warning", message, fixHint, null, DateTimeOffset.UnixEpoch);

    public static Task<PoolEmpty> ActivateAsync(this PoolRig rig, Guid bindingId, string subscriberType, CancellationToken cancellationToken = default) =>
        rig.Pair.A.CallAsync(
            AlertTargets.Activate,
            new AlertActivateRequest(subscriberType),
            PoolPluginJson.Default.AlertActivateRequest,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            BindingMeta(bindingId),
            cancellationToken);

    public static Task<PoolEmpty> DeliverAsync(this PoolRig rig, Guid bindingId, RepairsIssueRaisedEvent alert, CancellationToken cancellationToken = default) =>
        rig.Pair.A.CallAsync(
            AlertTargets.Deliver,
            new AlertDeliveryRequest(alert),
            PoolPluginJson.Default.AlertDeliveryRequest,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            BindingMeta(bindingId),
            cancellationToken);

    public static async Task<PoolCallException> ActivationFailureAsync(this PoolRig rig, Guid bindingId, string subscriberType) =>
        await Assert.ThrowsAsync<PoolCallException>(() => rig.ActivateAsync(bindingId, subscriberType));

    public static async Task<PoolCallException> DeliveryFailureAsync(this PoolRig rig, Guid bindingId, RepairsIssueRaisedEvent alert) =>
        await Assert.ThrowsAsync<PoolCallException>(() => rig.DeliverAsync(bindingId, alert));

    public static async Task<Guid> OpenActivatedAsync(this PoolRig rig, string subscriberType, string assemblySha256 = "sha-1", Guid? subjectId = null)
    {
        var bindingId = Guid.NewGuid();
        await rig.OpenScopeAsync(bindingId, assemblySha256, subjectId: subjectId);
        await rig.ActivateAsync(bindingId, subscriberType);
        return bindingId;
    }

    private static Dictionary<string, string> BindingMeta(Guid bindingId) =>
        new() { [PoolRequestMeta.Binding] = bindingId.ToString("N") };
}
