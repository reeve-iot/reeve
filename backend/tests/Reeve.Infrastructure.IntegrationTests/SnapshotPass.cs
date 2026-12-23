using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.IntegrationTests;

internal sealed class SnapshotPass : IAsyncDisposable
{
    private readonly NpgsqlConnection connection;
    private readonly ServiceProvider services = Services();

    private SnapshotPass(NpgsqlConnection connection)
    {
        this.connection = connection;
        Read = new ConfigurationRead(connection, services);
    }

    internal ConfigurationRead Read { get; }

    internal ReeveDbContext Db => Read.Db;

    internal WorkflowDbContext Workflows => Read.Workflows;

    internal static async Task<SnapshotPass> BeginAsync(ReeveDbContext source)
    {
        var connection = new NpgsqlConnection(source.Database.GetConnectionString());
        await connection.OpenAsync();
        return new SnapshotPass(connection);
    }

    internal static async Task<TResult> ReadAsync<TResult>(ReeveDbContext source, Func<ReeveDbContext, Task<TResult>> read)
    {
        await using var pass = await BeginAsync(source);
        return await read(pass.Db);
    }

    public async ValueTask DisposeAsync()
    {
        await Read.DisposeAsync();
        await connection.DisposeAsync();
        await services.DisposeAsync();
    }

    private static ServiceProvider Services()
    {
        var services = new ServiceCollection();
        services.AddDbContextPool<ReeveDbContext>(options => options
            .UseNpgsql("Host=unused").UseTimescaleDb()
            .ReplaceService<IModelCacheKeyFactory, ReeveModelCacheKeyFactory>()
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));
        services.AddDbContextPool<WorkflowDbContext>(options => options.UseNpgsql("Host=unused").UseWorkflowPostgreSqlSchema());
        return services.BuildServiceProvider();
    }
}
