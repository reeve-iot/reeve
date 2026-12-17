using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable]
public abstract record InstanceOperation([property: Id(0)] Guid ActingUserId)
{
    [GenerateSerializer, Immutable]
    public sealed record Stop(Guid ActingUserId) : InstanceOperation(ActingUserId);

    [GenerateSerializer, Immutable]
    public sealed record Start(Guid ActingUserId) : InstanceOperation(ActingUserId);

    [GenerateSerializer, Immutable]
    public sealed record Reload(Guid ActingUserId) : InstanceOperation(ActingUserId);
}
