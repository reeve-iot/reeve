using System.Text.Json.Serialization.Metadata;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

internal static class LeaseWireSamples
{
    private static readonly Guid InstanceId = Guid.Parse("0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68");

    public static Dictionary<string, (object Value, JsonTypeInfo Info)> Entries()
    {
        var entries = new Dictionary<string, (object, JsonTypeInfo)>();
        var json = PoolLeaseJson.Default;
        void Add<T>(string label, T value, JsonTypeInfo<T> info)
            where T : notnull =>
            entries.Add($"{typeof(T).Name}/{label}", (value, info));

        var command = new DeviceCommand(DeviceType.Light, [DeviceCommandValue.Toggle("isOn", true), DeviceCommandValue.Number("brightness", 42.5)]);

        Add("populated", new LeaseAcquireRequest(InstanceId, "bridge-1"), json.LeaseAcquireRequest);
        Add("held", new LeaseAcquireResponse("0123456789abcdef0123456789abcdef", 26_900), json.LeaseAcquireResponse);
        Add("none", new LeaseAcquireResponse(null, 0), json.LeaseAcquireResponse);
        Add("populated", new LeaseCheckRequest(InstanceId, ["a", "b"]), json.LeaseCheckRequest);
        Add("empty", new LeaseCheckRequest(InstanceId, []), json.LeaseCheckRequest);
        Add("populated", new LeaseCheckResponse([new LeaseValidity("a", 1_000), new LeaseValidity("b", 27_000)]), json.LeaseCheckResponse);
        Add("empty", new LeaseCheckResponse([]), json.LeaseCheckResponse);
        Add("populated", new LeaseReleaseRequest(InstanceId, "a"), json.LeaseReleaseRequest);
        Add("populated", new LeaseLostNotice(InstanceId, ["a", "b"]), json.LeaseLostNotice);
        Add("populated", new HolderTypedCommandRequest(InstanceId, "bridge-1", "src", command), json.HolderTypedCommandRequest);
        Add("populated", new HolderRawCommandRequest(InstanceId, "bridge-1", "src", "toggle", "{}"), json.HolderRawCommandRequest);
        Add("populated", new HolderResyncRequest(InstanceId, "bridge-1"), json.HolderResyncRequest);
        return entries;
    }
}
