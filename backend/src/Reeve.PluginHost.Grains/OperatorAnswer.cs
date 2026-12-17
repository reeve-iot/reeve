using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable]
public abstract record OperatorAnswer
{
    private protected OperatorAnswer()
    {
    }

    [GenerateSerializer, Immutable]
    public sealed record Accepted : OperatorAnswer;

    [GenerateSerializer, Immutable]
    public sealed record Refused(
        [property: Id(0)] string Code,
        [property: Id(1)] string Message) : OperatorAnswer;
}
