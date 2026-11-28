using Microsoft.EntityFrameworkCore;

namespace Reeve.Infrastructure.Persistence;

internal sealed class ObjectStorageGateDbContext : ReeveDbContext
{
    public ObjectStorageGateDbContext(DbContextOptions<ObjectStorageGateDbContext> options)
        : base(options)
    {
    }
}
