using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable]
public abstract record CallResult
{
    private protected CallResult()
    {
    }

    [GenerateSerializer, Immutable]
    public sealed record Ok([property: Id(0)] ReadOnlyMemory<byte> Payload) : CallResult;

    [GenerateSerializer, Immutable]
    public sealed record Failed(
        [property: Id(0)] string Code,
        [property: Id(1)] string Message,
        [property: Id(2)] IReadOnlyDictionary<string, string>? Data) : CallResult;

    [GenerateSerializer, Immutable]
    public sealed record NotRunning : CallResult;

    [GenerateSerializer, Immutable]
    public sealed record Unreachable : CallResult;

    [GenerateSerializer, Immutable]
    public sealed record Unconfirmed : CallResult;
}
