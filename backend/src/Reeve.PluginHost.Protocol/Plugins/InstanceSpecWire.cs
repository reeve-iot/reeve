using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class HostInstanceTargets
{
    public const string Spec = "host.instance.spec";
    public const string Release = "host.instance.release";
}

public sealed record InstanceSpecRequest(Guid InstanceId, string PluginTypeId, long Generation, string AssemblySha256, PluginTypeDescriptor? Described);

public sealed record InstanceSpecResponse(CreateInstanceRequest Create, string HomeReplicaId);

public sealed record InstanceReleaseRequest(Guid InstanceId, Guid BindingId);
