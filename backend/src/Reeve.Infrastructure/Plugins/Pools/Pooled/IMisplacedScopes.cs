namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal interface IMisplacedScopes
{
    Task<int> EndMisplacedAsync(CancellationToken cancellationToken);
}
