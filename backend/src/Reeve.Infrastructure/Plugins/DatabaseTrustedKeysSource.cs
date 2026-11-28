using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public sealed class DatabaseTrustedKeysSource(IServiceScopeFactory scopes) : ITrustedKeysSource
{
    public async Task<TrustedKeysConfig> ReadAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await TrustedKeysConfigLoader.LoadAsync(db, cancellationToken);
    }
}
