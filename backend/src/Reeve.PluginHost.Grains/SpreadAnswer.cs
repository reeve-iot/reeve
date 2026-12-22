using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.SpreadAnswer")]
public abstract record SpreadAnswer
{
    private protected SpreadAnswer()
    {
    }

    [GenerateSerializer, Immutable, Alias("reeve.pool.SpreadAnswer.Moving")]
    public sealed record Moving([property: Id(0)] int Instances) : SpreadAnswer;

    [GenerateSerializer, Immutable, Alias("reeve.pool.SpreadAnswer.Refused")]
    public sealed record Refused(
        [property: Id(0)] string Code,
        [property: Id(1)] string Message) : SpreadAnswer;

    [GenerateSerializer, Immutable, Alias("reeve.pool.SpreadAnswer.Unanswered")]
    public sealed record Unanswered : SpreadAnswer;
}

public static class SpreadRefusals
{
    public const string TooFewReplicasCode = "pool_spread_too_few_replicas";
    public const string MixedBuildsCode = "pool_spread_mixed_builds";
    public const string UnderWayCode = "pool_spread_under_way";
}
