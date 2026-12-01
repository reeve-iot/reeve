namespace Reeve.PluginHost.Protocol;

public sealed class PoolProtocolException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
