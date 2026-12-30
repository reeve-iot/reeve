using Npgsql;
using Orleans;
using Orleans.Placement;
using Orleans.Runtime;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Alias("reeve.test.ILocalProbeGrain")]
public interface ILocalProbeGrain : IGrainWithStringKey
{
    [Alias("Where")]
    Task<LocalProbeAnswer> WhereAsync();

    [Alias("OpenUnreachableDatabase")]
    Task OpenUnreachableDatabaseAsync();

    [Alias("LoseRunStoreAnswer")]
    Task LoseRunStoreAnswerAsync();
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

    public Task LoseRunStoreAnswerAsync() => throw new MachineRunStoreException(
        MachineRunStoreRules.StartUnconfirmed, "The answer was lost.");

    public async Task OpenUnreachableDatabaseAsync()
    {
        await using var connection = new NpgsqlConnection("Host=127.0.0.1;Port=1;Username=nobody");
        await connection.OpenAsync();
    }
}
