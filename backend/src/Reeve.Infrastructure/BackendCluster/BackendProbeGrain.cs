using Orleans;
using Orleans.Runtime;

namespace Reeve.Infrastructure.BackendCluster;

[Alias("reeve.IBackendProbeGrain")]
internal interface IBackendProbeGrain : IGrainWithStringKey
{
    [Alias("Read")]
    Task<string?> Read();

    [Alias("Write")]
    Task Write(string value);
}

[GenerateSerializer, Alias("reeve.BackendProbeState")]
internal sealed class BackendProbeState
{
    [Id(0)]
    public string? Value { get; set; }
}

internal sealed class BackendProbeGrain([PersistentState("probe")] IPersistentState<BackendProbeState> state) : Grain, IBackendProbeGrain
{
    public Task<string?> Read() => Task.FromResult(state.State.Value);

    public Task Write(string value)
    {
        state.State.Value = value;
        return state.WriteStateAsync();
    }
}
