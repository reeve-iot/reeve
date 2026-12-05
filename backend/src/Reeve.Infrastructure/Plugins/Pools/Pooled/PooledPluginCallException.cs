using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.PluginHost.Protocol.Plugins;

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

    internal static PooledPluginCallException OfVerification(string code, string problem) =>
        new(code, NativePluginRefusals.Occurrence(code, problem), NoData) { VerificationProblem = problem };

    public string Code { get; }

    internal string? VerificationProblem { get; private init; }

    internal bool IsVerificationVerdict =>
        VerificationProblem is not null && !string.Equals(Code, PluginCallCodes.PoolNotRunning, StringComparison.Ordinal);

    public new IReadOnlyDictionary<string, string> Data { get; }
}
