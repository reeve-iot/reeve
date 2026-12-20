using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.OperatorAnswer")]
public abstract record OperatorAnswer
{
    private protected OperatorAnswer()
    {
    }

    [GenerateSerializer, Immutable, Alias("reeve.pool.OperatorAnswer.Accepted")]
    public sealed record Accepted : OperatorAnswer;

    [GenerateSerializer, Immutable, Alias("reeve.pool.OperatorAnswer.Refused")]
    public sealed record Refused(
        [property: Id(0)] string Code,
        [property: Id(1)] string Message) : OperatorAnswer;

    [GenerateSerializer, Immutable, Alias("reeve.pool.OperatorAnswer.Stale")]
    public sealed record Stale([property: Id(0)] long HeldGeneration) : OperatorAnswer;
}
