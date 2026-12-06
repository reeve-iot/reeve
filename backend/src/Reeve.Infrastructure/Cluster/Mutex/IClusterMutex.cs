using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Cluster.Mutex;

public interface IClusterMutex : IDistributedLock
{
    string Key { get; }

    string Token { get; }

    CancellationToken Lost { get; }

    TimeSpan RemainingValidity { get; }
}

public interface IClusterMutexProvider
{
    Task<IClusterMutex?> TryAcquireAsync(string key, CancellationToken cancellationToken = default);
}
