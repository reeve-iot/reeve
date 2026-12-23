namespace Reeve.Infrastructure.BackendCluster;

internal interface ISiloDrain
{
    Task DrainAsync(CancellationToken cancellationToken);
}
