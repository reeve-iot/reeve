using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginSystemUserResolver
{
    Task<Guid> GetSystemUserIdAsync(CancellationToken ct);
}

internal sealed class SystemAdminUserResolver(IServiceScopeFactory scopeFactory) : IPluginSystemUserResolver
{
    public async Task<Guid> GetSystemUserIdAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await ResolveAsync(db, ct).ConfigureAwait(false);
    }

    internal static async Task<Guid> ResolveAsync(ReeveDbContext db, CancellationToken ct)
    {
        var id = await db.UserRoles
            .AsNoTracking()
            .Where(ur => ur.Role.IsSystem)
            .OrderBy(ur => ur.User.Status == UserStatus.Active ? 0 : 1)
            .ThenBy(ur => ur.UserId)
            .Select(ur => ur.UserId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (id == Guid.Empty)
            throw new InvalidOperationException("No system-administrator user exists to act as the plugin all-devices principal.");
        return id;
    }
}
