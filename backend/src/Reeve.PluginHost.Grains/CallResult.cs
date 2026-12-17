using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.CallResult")]
public abstract record CallResult
{
    private protected CallResult()
    {
    }

    [GenerateSerializer, Immutable, Alias("reeve.pool.CallResult.Ok")]
    public sealed record Ok([property: Id(0)] ReadOnlyMemory<byte> Payload) : CallResult;

    [GenerateSerializer, Immutable, Alias("reeve.pool.CallResult.Failed")]
    public sealed record Failed([property: Id(0)] Fault Fault) : CallResult;

    [GenerateSerializer, Immutable, Alias("reeve.pool.CallResult.NotRunning")]
    public sealed record NotRunning : CallResult;

    [GenerateSerializer, Immutable, Alias("reeve.pool.CallResult.Unreachable")]
    public sealed record Unreachable : CallResult;

    [GenerateSerializer, Immutable, Alias("reeve.pool.CallResult.Unconfirmed")]
    public sealed record Unconfirmed : CallResult;
}
