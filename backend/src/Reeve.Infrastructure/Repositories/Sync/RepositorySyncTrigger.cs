using Orleans;

namespace Reeve.Infrastructure.Repositories.Sync;

[GenerateSerializer, Alias("reeve.repositories.RepositorySyncTrigger")]
public enum RepositorySyncTrigger
{
    Requested,
    Scheduled,
}
