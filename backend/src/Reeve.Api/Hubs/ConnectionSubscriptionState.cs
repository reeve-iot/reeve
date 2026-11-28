using System.Collections.Immutable;

namespace Reeve.Api.Hubs;

public sealed record ConnectionSubscriptionState(
    ImmutableHashSet<Guid> SubscribedDeviceIds,
    bool HasOptedIn)
{
    public static ConnectionSubscriptionState Empty { get; } = new(ImmutableHashSet<Guid>.Empty, false);
}
