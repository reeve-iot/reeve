using Orleans;
using Orleans.Placement;
using Orleans.Runtime;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Alias("reeve.test.ILocalProbeGrain")]
public interface ILocalProbeGrain : IGrainWithStringKey
{
    [Alias("Where")]
    Task<LocalProbeAnswer> WhereAsync();
}

[GenerateSerializer, Immutable, Alias("reeve.test.LocalProbeAnswer")]
public sealed record LocalProbeAnswer(
    [property: Id(0)] string Silo,
    [property: Id(1)] Guid Activation);

[PreferLocalPlacement]
internal sealed class LocalProbeGrain(ILocalSiloDetails silo) : Grain, ILocalProbeGrain
{
    private readonly Guid activation = Guid.NewGuid();

    public Task<LocalProbeAnswer> WhereAsync() => Task.FromResult(new LocalProbeAnswer(silo.Name, activation));
}
