using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

namespace Reeve.Infrastructure.Persistence;

internal static class ReeveDatabaseOptions
{
    public static TBuilder UseReeveDatabase<TBuilder>(
        this TBuilder options, string? connectionString, Action<NpgsqlDbContextOptionsBuilder>? configure = null)
        where TBuilder : DbContextOptionsBuilder
    {
        options.UseNpgsql(connectionString, configure)
            .UseTimescaleDb()
            .ReplaceService<IModelCacheKeyFactory, ReeveModelCacheKeyFactory>()
            .ConfigureWarnings(warnings => warnings.Ignore(RelationalEventId.PendingModelChangesWarning));
        return options;
    }
}
