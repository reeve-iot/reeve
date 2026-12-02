namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public sealed class PooledPluginCallException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
