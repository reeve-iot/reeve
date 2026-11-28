using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Reeve.Infrastructure.Persistence;

public sealed class ReeveDbContextFactory : IDesignTimeDbContextFactory<ReeveDbContext>
{
    public ReeveDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("REEVE_PRIMARY_DB_CONNECTION")
            ?? "Host=localhost;Port=5432;Database=reeve;Username=reeve;Password=reeve";

        var optionsBuilder = new DbContextOptionsBuilder<ReeveDbContext>();
        optionsBuilder.UseNpgsql(connectionString).UseTimescaleDb();

        return new ReeveDbContext(optionsBuilder.Options);
    }
}
