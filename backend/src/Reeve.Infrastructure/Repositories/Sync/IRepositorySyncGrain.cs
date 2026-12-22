using Orleans;

namespace Reeve.Infrastructure.Repositories.Sync;

[Alias("reeve.repositories.IRepositorySyncGrain")]
internal interface IRepositorySyncGrain : IGrainWithStringKey
{
    [Alias("Sync"), ResponseTimeout("00:10:00")]
    Task<RepositorySyncResult> SyncAsync(Guid? actorUserId, RepositorySyncTrigger trigger);
}
