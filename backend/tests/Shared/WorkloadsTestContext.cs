using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Reeve.Workloads.EntityFrameworkCore.PostgreSql;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Workloads.Testing;

internal static partial class WorkloadsTestContext
{
    private static readonly ConditionalWeakTable<ReeveDbContext, WorkloadsDbContext> Cache = new();

    public static WorkloadsDbContext Workloads(this ReeveDbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        return Cache.GetValue(dbContext, Build);
    }

    public static WorkloadsDbContext For(ReeveDbContext dbContext) => dbContext.Workloads();

    public static async Task<int> SaveAllAsync(
        this ReeveDbContext dbContext, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        var saved = await dbContext.SaveChangesAsync(cancellationToken);
        if (Cache.TryGetValue(dbContext, out var workloads))
        {
            saved += await workloads.SaveChangesAsync(cancellationToken);
        }

        return saved;
    }

    public static int SaveAll(this ReeveDbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        var saved = dbContext.SaveChanges();
        if (Cache.TryGetValue(dbContext, out var workloads))
        {
            saved += workloads.SaveChanges();
        }

        return saved;
    }

    public static void ClearAllTracked(this ReeveDbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        dbContext.ChangeTracker.Clear();
        if (Cache.TryGetValue(dbContext, out var workloads))
        {
            workloads.ChangeTracker.Clear();
        }
    }

    public static IDisposable FailSavesOf(DbContext context, string message)
    {
        ArgumentNullException.ThrowIfNull(context);
        void Fail(object? sender, SavingChangesEventArgs args) => throw new InvalidOperationException(message);
        context.SavingChanges += Fail;
        return new SaveFaultScope(() => context.SavingChanges -= Fail);
    }

    private sealed class SaveFaultScope(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    static partial void TryBuildInMemory(ReeveDbContext dbContext, ref WorkloadsDbContext? context);

    internal static IEnumerable<IInterceptor> InterceptorsOf(ReeveDbContext dbContext)
        => dbContext.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.Interceptors
           ?? Enumerable.Empty<IInterceptor>();

    private static WorkloadsDbContext Build(ReeveDbContext dbContext)
    {
        WorkloadsDbContext? inMemory = null;
        TryBuildInMemory(dbContext, ref inMemory);
        if (inMemory is not null)
        {
            return inMemory;
        }

        if (dbContext.Database.GetPendingMigrations().Any())
        {
            MigrateWorkflowSchema(dbContext);
        }

        dbContext.Database.Migrate();

        var workloads = Unmigrated(dbContext);
        workloads.Database.Migrate();
        return workloads;
    }

    public static WorkloadsDbContext Unmigrated(ReeveDbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        var storeOptions = new WorkloadsStoreOptions();
        var interceptors = InterceptorsOf(dbContext).ToArray();
        var builder = new DbContextOptionsBuilder<WorkloadsDbContext>().AddInterceptors(interceptors);
        if (interceptors.Contains(BulkWriteTagger.Shared))
        {
            builder.UseChangeUpsertRunner();
        }

        builder.UseNpgsql(
            dbContext.Database.GetDbConnection(),
            npgsql =>
            {
                npgsql.MigrationsAssembly(
                    typeof(WorkloadsPostgreSqlConventions).Assembly.GetName().Name);
                npgsql.MigrationsHistoryTable(storeOptions.MigrationsHistoryTable, storeOptions.Schema);
            });

        return new WorkloadsDbContext(builder.Options, storeOptions);
    }

    private static void MigrateWorkflowSchema(ReeveDbContext dbContext)
    {
        var connectionString = dbContext.Database.GetConnectionString()
            ?? throw new InvalidOperationException("The host context has no connection string to migrate the workflow schema over.");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflows(workflows => workflows.ConfigureDbContext(options => options.UseNpgsql(connectionString)))
            .AddPostgreSqlSchema();
        using var provider = services.BuildServiceProvider();
        provider.EnsureWorkflowsDatabaseAsync(WorkflowDatabaseMode.MigrateThenVerify).GetAwaiter().GetResult();
    }
}
