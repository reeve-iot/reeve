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

    private PooledPluginCallException(string code, string problem, bool verification)
        : this(code, $"{code}: {problem}", NoData)
    {
        VerificationProblem = verification ? problem : null;
    }

    internal static PooledPluginCallException OfVerification(string code, string problem) => new(code, problem, true);

    public string Code { get; }

    internal string? VerificationProblem { get; }

    public new IReadOnlyDictionary<string, string> Data { get; }
}
