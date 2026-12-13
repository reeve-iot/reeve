using Reeve.Infrastructure.Plugins.Catalogue;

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

    internal static PooledPluginCallException OfNotPoolHost(string message, bool namesOtherHost) =>
        new(Reeve.Application.Plugins.PluginInstanceNotPoolHostException.ErrorCode, message, NoData) { NamesOtherHost = namesOtherHost };

    internal static PooledPluginCallException OfVerification(string code, string problem, string? awayPoolId = null, string? unsettledPoolId = null, string? absence = null) =>
        new(code, NativePluginRefusals.Occurrence(code, problem), NoData)
        {
            VerificationProblem = problem, AwayPoolId = awayPoolId, UnsettledPoolId = unsettledPoolId, Absence = absence,
        };

    public string Code { get; }

    internal bool NamesOtherHost { get; private init; }

    internal string? VerificationProblem { get; private init; }

    internal string? AwayPoolId { get; init; }

    internal string? Absence { get; init; }

    internal string? UnsettledPoolId { get; init; }

    internal bool IsVerificationVerdict => VerificationProblem is not null && !PooledCallFailures.CarriesNoVersion(this);

    public new IReadOnlyDictionary<string, string> Data { get; }
}
