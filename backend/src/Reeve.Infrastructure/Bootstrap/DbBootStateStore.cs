using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Bootstrap;

public sealed class DbBootStateStore : IBootStateStore
{
    private readonly IServiceScopeFactory scopeFactory;

    public DbBootStateStore(IServiceScopeFactory scopeFactory)
    {
        this.scopeFactory = scopeFactory;
    }

    public async Task<BootState> ReadAsync(CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entity = await db.BootStates.AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        if (entity is null)
        {
            return BootState.Fresh;
        }
        return new BootState(
            entity.ConsecutiveFailures,
            entity.LastSuccessfulBootUtc,
            entity.LastFailureUtc,
            entity.LastFailureReason);
    }

    public async Task WriteAsync(BootState state, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entity = await db.BootStates.SingleOrDefaultAsync(cancellationToken);
        if (entity is null)
        {
            entity = new BootStateEntity { Singleton = true };
            db.BootStates.Add(entity);
        }
        entity.ConsecutiveFailures = state.ConsecutiveFailures;
        entity.LastSuccessfulBootUtc = state.LastSuccessfulBootUtc;
        entity.LastFailureUtc = state.LastFailureUtc;
        entity.LastFailureReason = state.LastFailureReason;
        await db.SaveChangesAsync(cancellationToken);
    }
}
