namespace Reeve.Infrastructure.BackendCluster;

internal interface IAfterSiloStop
{
    Task AfterSiloStopAsync(CancellationToken cancellationToken);
}
