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
    private readonly NativeType type;
    private readonly string name;
    private readonly IPluginHostServices services;

    private NativeAlertSubscriber(NativeType type, string name, IPluginHostServices services)
    {
        this.type = type;
        this.name = name;
        this.services = services;
    }

    public static NativeAlertSubscriber Start(NativeType type, string name, IPluginHostServices services)
    {
        type.AskAsync(NativeOperations.AlertSubscribe, new AlertSubscribeRequest(name), services, CancellationToken.None).GetAwaiter().GetResult();
        return new NativeAlertSubscriber(type, name, services);
    }

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) =>
        type.AskAsync(NativeOperations.AlertDeliver, new AlertDeliverRequest(name, alert), services, ct);

    public ValueTask DisposeAsync() =>
        new(type.AskAsync(NativeOperations.AlertUnsubscribe, new AlertUnsubscribeRequest(name), services, CancellationToken.None));
}
