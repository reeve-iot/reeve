using System.Text;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class EndpointTargets
{
    public const string Handle = "plugin.http.handle";
}

public sealed record HttpRequestWire(string Method, string Path, string? Query, IReadOnlyDictionary<string, string> Headers, string? Body)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("Method = ").Append(Method)
            .Append(", Path = ").Append(Path)
            .Append(", Headers = ").Append(FlowWirePrint.Names(Headers.Keys))
            .Append(", Body = ").Append(Body is null ? "null" : Body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return true;
    }
}

public sealed record HttpHandleRequest(Guid InstanceId, HttpRequestWire Request);

public sealed record HttpResponseWire(int Status, IReadOnlyDictionary<string, string> Headers, string? Body)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("Status = ").Append(Status)
            .Append(", Headers = ").Append(FlowWirePrint.Names(Headers.Keys))
            .Append(", Body = ").Append(Body is null ? "null" : Body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return true;
    }
}
