namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public sealed class PooledPluginCallException : Exception
{
    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    public PooledPluginCallException(string code, string message)
        : this(code, message, NoData)
    {
    }

    public PooledPluginCallException(string code, string message, IReadOnlyDictionary<string, string> data)
        : base(message)
    {
        Code = code;
        Data = data;
    }

    public string Code { get; }

    public new IReadOnlyDictionary<string, string> Data { get; }
}
