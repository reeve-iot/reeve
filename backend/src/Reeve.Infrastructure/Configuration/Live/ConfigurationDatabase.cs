using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Configuration.Live;

public sealed class ConfigurationDatabase(IConfiguration configuration, IServiceProvider services)
{
    private const int MaxConnections = 4;

    private readonly string connectionString = PoolOf(configuration);

    public Task<TRows> ReadAsync<TRows>(
        Func<ConfigurationRead, CancellationToken, Task<TRows>> load, CancellationToken cancellationToken) =>
        ReadAsync(load, inSnapshot: true, cancellationToken);

    public async Task<TRows> ReadAsync<TRows>(
        Func<ConfigurationRead, CancellationToken, Task<TRows>> load, bool inSnapshot, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var read = new ConfigurationRead(connection, services, inSnapshot);
        return await load(read, cancellationToken).ConfigureAwait(false);
    }

    private static string PoolOf(IConfiguration configuration)
    {
        var primary = PrimaryConnectionString.Bound(configuration, configuration.GetConnectionString("PrimaryDatabase")
            ?? throw new InvalidOperationException("Connection string 'PrimaryDatabase' is not configured."));
        primary.ApplicationName = (string.IsNullOrEmpty(primary.ApplicationName) ? "reeve" : primary.ApplicationName) + "-configuration";
        primary.MaxPoolSize = MaxConnections;
        return primary.ConnectionString;
    }
}

public sealed class ConfigurationRead(NpgsqlConnection connection, IServiceProvider services, bool inSnapshot = true) : IAsyncDisposable
{
    private NpgsqlTransaction? snapshot;
    private ReeveDbContext? db;
    private WorkflowDbContext? workflows;
    private AsyncServiceScope? workloadsScope;
    private WorkloadsDbContext? workloads;

    public NpgsqlConnection Connection => connection;

    public TimeProvider Time => services.GetRequiredService<TimeProvider>();

    public ReeveDbContext Db => db ??= InSnapshot(new ReeveDbContext(OnConnection<ReeveDbContext>()));

    public WorkflowDbContext Workflows => workflows ??= InSnapshot(new WorkflowDbContext(OnConnection<WorkflowDbContext>()));

    public WorkloadsDbContext Workloads => workloads ??= InSnapshot(ScopedWorkloads());

    public async ValueTask DisposeAsync()
    {
        foreach (var opened in new IAsyncDisposable?[] { workloadsScope, workflows, db, snapshot })
        {
            if (opened is not null)
            {
                await opened.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private WorkloadsDbContext ScopedWorkloads()
    {
        var scope = services.CreateAsyncScope();
        workloadsScope = scope;
        var context = scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>();
        context.Database.SetDbConnection(connection);
        return context;
    }

    private DbContextOptions<TContext> OnConnection<TContext>() where TContext : DbContext =>
        new DbContextOptionsBuilder<TContext>(services.GetRequiredService<DbContextOptions<TContext>>())
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .UseNpgsql(connection)
            .Options;

    private TContext InSnapshot<TContext>(TContext context) where TContext : DbContext
    {
        if (!inSnapshot)
        {
            return context;
        }

        snapshot ??= connection.BeginTransaction(IsolationLevel.RepeatableRead);
        context.Database.UseTransaction(snapshot);
        return context;
    }
}
