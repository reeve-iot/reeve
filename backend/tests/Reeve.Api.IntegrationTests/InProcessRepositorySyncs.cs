using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Repositories.Sync;

namespace Reeve.Api.IntegrationTests;

internal sealed class InProcessRepositorySyncs(IServiceScopeFactory scopes) : IRepositorySyncs
{
    public async Task<RepositorySyncResult> SyncAsync(
        RepositorySyncKind kind, Guid repositoryId, Guid? actorUserId, RepositorySyncTrigger trigger, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RepositorySyncWork>()
            .RunAsync(new RepositorySyncTarget(kind, repositoryId), actorUserId, trigger, cancellationToken);
    }
}
