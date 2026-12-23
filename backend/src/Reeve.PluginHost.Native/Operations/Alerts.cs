using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Loading;
using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal sealed class AlertOperations : OperationGroup
{
    public override void Register(OperationRegistry operations)
    {
        operations.Answered(NativeOperations.AlertSubscribe);
        operations.Answered(NativeOperations.AlertDeliver);
        operations.Answered(NativeOperations.AlertUnsubscribe);
    }

    public override IEnumerable<PluginAlertSubscriber> AlertSubscribers(NativeType type) =>
        type.Declared.Parts.AlertSubscribers.Select(declared =>
            new PluginAlertSubscriber(declared.TypeName, services => NativeAlertSubscriber.Start(type, declared.TypeName, services)));
}

internal sealed class NativeAlertSubscriber : ISystemAlertSubscriber, IAsyncDisposable
{
    private readonly Guid id = Guid.NewGuid();
    private readonly NativeType type;
    private readonly string name;
    private readonly IPluginHostServices services;
    private readonly NativeHost host;

    private NativeAlertSubscriber(NativeType type, string name, IPluginHostServices services)
    {
        this.type = type;
        this.name = name;
        this.services = services;
        host = NativeHost.ForSubscription(type, services);
    }

    public static NativeAlertSubscriber Start(NativeType type, string name, IPluginHostServices services)
    {
        var subscriber = new NativeAlertSubscriber(type, name, services);
        try
        {
            subscriber.host.AskAsync(NativeOperations.AlertSubscribe, new AlertSubscribeRequest(subscriber.id, name), null, null, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch
        {
            subscriber.host.End();
            throw;
        }

        return subscriber;
    }

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) =>
        type.AskAsync(NativeOperations.AlertDeliver, new AlertDeliverRequest(id, name, alert), services, ct);

    public async ValueTask DisposeAsync()
    {
        host.GiveUp();
        try
        {
            await type.AskAsync(NativeOperations.AlertUnsubscribe, new AlertUnsubscribeRequest(id, name), services, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            host.End();
        }
    }
}
