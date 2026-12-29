using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Repositories.Sync;

namespace Reeve.Tests.Shared;

internal sealed class DirectRepositorySyncs(Func<object> createService) : IRepositorySyncs
{
    public Task<RepositorySyncResult> SyncAsync(
        RepositorySyncKind kind, Guid repositoryId, Guid? actorUserId, RepositorySyncTrigger trigger, CancellationToken cancellationToken) =>
        new RepositorySyncWork(new SingleService(createService()), NullLogger<RepositorySyncWork>.Instance)
            .RunAsync(new RepositorySyncTarget(kind, repositoryId), actorUserId, trigger, cancellationToken);

    private sealed class SingleService(object service) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType.IsInstanceOfType(service) ? service : null;
    }

    public Task StartDueAsync() => Task.CompletedTask;
}
