using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class HostInstanceTargets
{
    public const string Spec = "host.instance.spec";
    public const string Release = "host.instance.release";
}

public sealed record InstanceSpecRequest(Guid InstanceId, string PluginTypeId, long Generation, string AssemblySha256, PluginTypeDescriptor? Described, DescribeRefusal? Refused);

public sealed record DescribeRefusal(string Code, string Message);

public sealed record InstanceSpecResponse(CreateInstanceRequest Create, string HomeReplicaId);

public sealed record InstanceReleaseRequest(Guid InstanceId, Guid BindingId);
