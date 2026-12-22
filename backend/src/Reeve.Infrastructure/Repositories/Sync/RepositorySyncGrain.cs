using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Repositories.Sync;

internal sealed class RepositorySyncGrain(IApplicationScopes scopes, IApplicationClock clock) : Grain, IRepositorySyncGrain
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);

    public async Task<RepositorySyncResult> SyncAsync(Guid? actorUserId, RepositorySyncTrigger trigger)
    {
        await using var scope = scopes.Open();
        var stopping = scope.ServiceProvider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        using var limit = new CancellationTokenSource(Limit, clock.Time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping, limit.Token);
        return await scope.ServiceProvider.GetRequiredService<RepositorySyncWork>()
            .RunAsync(RepositorySyncTarget.FromKey(this.GetPrimaryKeyString()), actorUserId, trigger, stop.Token);
    }
}
