using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class HostInstanceTargets
{
    public const string Spec = "host.instance.spec";
}

public sealed record InstanceSpecRequest(Guid InstanceId, string PluginTypeId, string AssemblySha256, PluginTypeDescriptor? Described, DescribeRefusal? Refused);

public sealed record DescribeRefusal(string Code, string Message);

public sealed record InstanceSpecResponse(CreateInstanceRequest Create);
