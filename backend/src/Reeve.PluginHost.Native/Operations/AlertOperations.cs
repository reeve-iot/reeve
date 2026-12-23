using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginNative;
using Reeve.PluginPackaging;

namespace Reeve.PluginHost.Native.Operations;

internal static class AlertOperations
{
    public static IReadOnlyList<PluginAlertSubscriber> Subscribers(NativePluginFile file, INativeCalls plugin) =>
        file.Declared.Parts.AlertSubscribers
            .Select(declared => new PluginAlertSubscriber(declared.TypeName, services => Subscribe(plugin, declared.TypeName, services)))
            .ToArray();

    private static NativeAlertSubscriber Subscribe(INativeCalls plugin, string name, IPluginHostServices services)
    {
        var subscriber = new NativeAlertSubscriber(plugin, new AlertRequests(name), services);
        subscriber.SubscribeAsync().GetAwaiter().GetResult();
        return subscriber;
    }
}

internal sealed class AlertRequests(string subscriber)
{
    public AlertSubscribeRequest Subscribe() => new(subscriber);

    public AlertDeliverRequest Deliver(RepairsIssueRaisedEvent alert) => new(subscriber, alert);

    public AlertUnsubscribeRequest Unsubscribe() => new(subscriber);
}

internal sealed class NativeAlertSubscriber(INativeCalls plugin, AlertRequests requests, IPluginHostServices services)
    : ISystemAlertSubscriber, IAsyncDisposable
{
    public Task SubscribeAsync() =>
        AskAsync(NativeOperations.AlertSubscribe, requests.Subscribe(), CancellationToken.None);

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) =>
        AskAsync(NativeOperations.AlertDeliver, requests.Deliver(alert), ct);

    public ValueTask DisposeAsync() =>
        new(AskAsync(NativeOperations.AlertUnsubscribe, requests.Unsubscribe(), CancellationToken.None));

    private async Task AskAsync<TRequest>(NativeOperation<TRequest, Empty> operation, TRequest request, CancellationToken cancellationToken)
        where TRequest : class
    {
        try
        {
            await plugin.CallAsync(operation.Name, NativeJson.Write(request), services, cancellationToken).ConfigureAwait(false);
        }
        catch (NativeFailureException failure)
        {
            throw AsPluginException(failure.Error);
        }
    }

    private static Exception AsPluginException(NativeError error) =>
        error.Code switch
        {
            NativeErrorCodes.NotSupported => new NotSupportedException(error.Message),
            NativeErrorCodes.InvalidArgument => new ArgumentException(error.Message),
            NativeErrorCodes.InvalidOperation => new InvalidOperationException(error.Message),
            _ => new PoolCallException(PluginCallCodes.PluginFailed, $"{error.Code}: {error.Message}"),
        };
}
