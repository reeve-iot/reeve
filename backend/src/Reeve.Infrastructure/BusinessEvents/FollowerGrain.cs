using Orleans;
using Orleans.BroadcastChannel;
using Orleans.Runtime;

namespace Reeve.Infrastructure.BusinessEvents;

[Alias("reeve.events.IFollowerGrain")]
internal interface IFollowerGrain : IGrainWithStringKey;

[ImplicitChannelSubscription(BusinessEventChannel.Name)]
internal abstract class FollowerGrain(BusinessEventInbox inbox) : Grain, IFollowerGrain, IOnBroadcastChannelSubscribed
{
    public Task OnSubscribed(IBroadcastChannelSubscription streamSubscription) =>
        streamSubscription.Attach<BusinessEventEnvelope>(
            (envelope, ct) => inbox.DeliverAsync(this.GetGrainId().Type.ToString(), envelope, ct),
            (error, _) => Task.FromException(error));
}
