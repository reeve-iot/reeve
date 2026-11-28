using Microsoft.EntityFrameworkCore;

namespace Reeve.Infrastructure.Persistence;

public sealed class ReeveReadDbContext : ReeveDbContext
{
    public ReeveReadDbContext(DbContextOptions<ReeveReadDbContext> options)
        : base(options)
    {
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess) => throw ReadOnly();

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default) =>
        throw ReadOnly();

    private static InvalidOperationException ReadOnly() =>
        new("The read context never saves; write through ReeveDbContext.");
}
