using System.Collections.Concurrent;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class TestDbContextFactory
{
    private const string PostgresUser = "reeve";
    private const string PostgresPassword = "reeve";

    internal static string PostgresHost { get; set; } = "127.0.0.1";
    internal static int PostgresPort { get; set; } = 5432;

    internal const string TemplateDatabaseName = "infra_test_template";

    private const int MaxLiveDatabases = 16;

    private static readonly object DatabaseLifetimeGate = new();
    private static readonly LinkedList<string> LiveDatabases = new();
    private static readonly List<string> PinnedDatabases = [];
    private static volatile bool templateReady;
    private static volatile string? superuserConnection;
    private static volatile bool copyWithoutWal;

    private static string AdminConnectionString =>
        $"Host={PostgresHost};Port={PostgresPort};Database=reeve;Username={PostgresUser};Password={PostgresPassword};Include Error Detail=true;Pooling=false;Command Timeout=120";

    public static async Task MigrateEveryChainAsync(ReeveDbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        await MigrateWorkflowSchemaAsync(dbContext.Database.GetConnectionString()!);
        await dbContext.Database.MigrateAsync();
        await UnscheduleBackgroundJobsAsync(dbContext);
    }

    internal static Task<int> UnscheduleBackgroundJobsAsync(ReeveDbContext dbContext) =>
        dbContext.Database.ExecuteSqlRawAsync(
            "SELECT alter_job(job_id, scheduled => false) FROM timescaledb_information.jobs WHERE scheduled;");

    public static void MigrateEveryChain(ReeveDbContext dbContext) =>
        MigrateEveryChainAsync(dbContext).GetAwaiter().GetResult();

    internal static async Task MigrateWorkflowSchemaAsync(string connectionString)
    {
        await using var provider = WorkflowProvider(connectionString);
        await provider.EnsureWorkflowsDatabaseAsync(WorkflowDatabaseMode.MigrateThenVerify);
    }

    internal static WorkflowDbContext WorkflowContext(string connectionString) =>
        WorkflowProvider(connectionString).CreateScope().ServiceProvider.GetRequiredService<WorkflowDbContext>();

    private static ServiceProvider WorkflowProvider(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflows(workflows => workflows.ConfigureDbContext(options => options.UseNpgsql(connectionString)))
            .AddPostgreSqlSchema();

        return services.BuildServiceProvider();
    }

    private static string ConnectionStringFor(string dbName) =>
        $"Host={PostgresHost};Port={PostgresPort};Database={dbName};Username={PostgresUser};Password={PostgresPassword};Include Error Detail=true;Pooling=false;Command Timeout=120";

    internal static string ConnectionStringForTestDatabase(string databaseName) => ConnectionStringFor(GetDbName(databaseName));

    public static IDataProtectionProvider DataProtectionProvider { get; } = new EphemeralDataProtectionProvider();

    internal static async Task EnsureTemplateAsync(string superuserConnectionString)
    {
        superuserConnection = superuserConnectionString;

        await using (var settings = new NpgsqlConnection(AdminConnectionString))
        {
            await settings.OpenAsync();
            await using var walLevel = new NpgsqlCommand("SHOW wal_level;", settings);
            copyWithoutWal = (await walLevel.ExecuteScalarAsync()) as string == "minimal";
        }

        await using (var connection = new NpgsqlConnection(AdminConnectionString))
        {
            await connection.OpenAsync();
            await ExecuteAsync(connection, $"DROP DATABASE IF EXISTS \"{TemplateDatabaseName}\" WITH (FORCE);");
            await ExecuteAsync(connection, $"CREATE DATABASE \"{TemplateDatabaseName}\";");
        }

        await MigrateWorkflowSchemaAsync(ConnectionStringFor(TemplateDatabaseName));

        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(ConnectionStringFor(TemplateDatabaseName))
            .UseTimescaleDb()
            .Options;
        await using (var dbContext = new ReeveDbContext(options))
        {
            await dbContext.Database.MigrateAsync();
            await UnscheduleBackgroundJobsAsync(dbContext);
        }

        NpgsqlConnection.ClearAllPools();

        await using (var connection = new NpgsqlConnection(AdminConnectionString))
        {
            await connection.OpenAsync();
            await ExecuteAsync(connection, $"ALTER DATABASE \"{TemplateDatabaseName}\" WITH ALLOW_CONNECTIONS false;");
        }

        await using (var superuser = new NpgsqlConnection(superuserConnectionString))
        {
            await superuser.OpenAsync();
            await ExecuteAsync(superuser, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{TemplateDatabaseName}';");
        }

        templateReady = true;
    }

    internal static async Task DropCreatedDatabasesAsync()
    {
        string[] remaining;
        lock (DatabaseLifetimeGate)
        {
            remaining = [.. LiveDatabases, .. PinnedDatabases];
            LiveDatabases.Clear();
            PinnedDatabases.Clear();
        }

        templateReady = false;

        await using var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        foreach (var dbName in remaining.Append(TemplateDatabaseName))
        {
            TryDropDatabase(connection, dbName);
        }
    }

    private static bool TryDropDatabase(NpgsqlConnection connection, string dbName)
    {
        try
        {
            Execute(connection, $"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE);");
            return true;
        }
        catch (PostgresException)
        {
            if (superuserConnection is null)
            {
                return false;
            }
        }

        try
        {
            using var superuser = new NpgsqlConnection(superuserConnection);
            superuser.Open();
            Execute(superuser, $"ALTER DATABASE \"{dbName}\" WITH ALLOW_CONNECTIONS false;");
            Execute(superuser, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{dbName}';");
            Execute(superuser, $"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE);");
            return true;
        }
        catch (PostgresException)
        {
            return false;
        }
    }

    private static void Execute(NpgsqlConnection connection, string sql)
    {
        using var command = new NpgsqlCommand(sql, connection);
        command.ExecuteNonQuery();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static void RecreateDatabase(NpgsqlConnection connection, string dbName, bool withSchema)
    {
        Execute(connection, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{dbName}' AND pid <> pg_backend_pid() AND usename = current_user;");
        Execute(connection, $"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE);");

        if (withSchema && templateReady)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var strategy = copyWithoutWal ? " STRATEGY = FILE_COPY" : string.Empty;
                    Execute(connection, $"CREATE DATABASE \"{dbName}\" TEMPLATE \"{TemplateDatabaseName}\"{strategy};");
                    return;
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ObjectInUse && attempt < 4)
                {
                    Thread.Sleep(250);
                }
            }
        }

        Execute(connection, $"CREATE DATABASE \"{dbName}\";");
    }

    private static void TrackAndRecycle(NpgsqlConnection connection, string dbName)
    {
        List<string> retire = [];
        lock (DatabaseLifetimeGate)
        {
            LiveDatabases.Remove(dbName);
            LiveDatabases.AddLast(dbName);
            while (LiveDatabases.Count > MaxLiveDatabases)
            {
                retire.Add(LiveDatabases.First!.Value);
                LiveDatabases.RemoveFirst();
            }
        }

        foreach (var stale in retire)
        {
            if (!TryDropDatabase(connection, stale))
            {
                lock (DatabaseLifetimeGate)
                {
                    LiveDatabases.AddFirst(stale);
                }
            }
        }
    }

    private static void Touch(string dbName)
    {
        lock (DatabaseLifetimeGate)
        {
            if (LiveDatabases.Remove(dbName))
            {
                LiveDatabases.AddLast(dbName);
            }
        }
    }

    public static ReeveDbContext Create(
        string databaseName,
        bool ensureFresh = true,
        bool ensureCreated = true,
        IEnumerable<IInterceptor>? interceptors = null,
        Action<DbContextOptionsBuilder>? configure = null)
    {
        var dbName = GetDbName(databaseName);
        var copiedFromTemplate = false;

        if (ensureFresh)
        {
            using var connection = new NpgsqlConnection(AdminConnectionString);
            connection.Open();
            RecreateDatabase(connection, dbName, ensureCreated);
            copiedFromTemplate = ensureCreated && templateReady;
            TrackAndRecycle(connection, dbName);
        }
        else
        {
            Touch(dbName);
        }

        var optionsBuilder = new DbContextOptionsBuilder<ReeveDbContext>()
            .WithApplicationServices()
            .UseNpgsql(ConnectionStringFor(dbName))
            .UseTimescaleDb();
        if (interceptors is not null)
        {
            optionsBuilder.AddInterceptors(interceptors);
        }

        configure?.Invoke(optionsBuilder);

        var dbContext = new ReeveDbContext(optionsBuilder.Options);
        if (ensureFresh && ensureCreated && !copiedFromTemplate)
        {
            MigrateEveryChain(dbContext);
        }
        return dbContext;
    }

    internal static async Task<ReeveDbContext> CreatePinnedAsync()
    {
        var dbName = GetDbName(Guid.NewGuid().ToString("n"));
        await using (var connection = new NpgsqlConnection(AdminConnectionString))
        {
            await connection.OpenAsync();
            RecreateDatabase(connection, dbName, withSchema: true);
        }

        lock (DatabaseLifetimeGate)
        {
            PinnedDatabases.Add(dbName);
        }

        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .WithApplicationServices()
            .UseNpgsql(ConnectionStringFor(dbName))
            .UseTimescaleDb()
            .Options;
        return new ReeveDbContext(options);
    }

    public static async Task<ReeveDbContext> CreateAsync(string? databaseName = null, bool ensureFresh = true, bool ensureCreated = true)
    {
        databaseName ??= Guid.NewGuid().ToString("n");
        var dbName = GetDbName(databaseName);
        var copiedFromTemplate = false;

        if (ensureFresh)
        {
            await using var connection = new NpgsqlConnection(AdminConnectionString);
            await connection.OpenAsync();
            RecreateDatabase(connection, dbName, ensureCreated);
            copiedFromTemplate = ensureCreated && templateReady;
            TrackAndRecycle(connection, dbName);
        }
        else
        {
            Touch(dbName);
        }

        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .WithApplicationServices()
            .UseNpgsql(ConnectionStringFor(dbName))
            .UseTimescaleDb()
            .Options;

        var dbContext = new ReeveDbContext(options);
        if (ensureFresh && ensureCreated && !copiedFromTemplate)
        {
            await MigrateEveryChainAsync(dbContext);
        }
        return dbContext;
    }

    private static string GetDbName(string databaseName)
    {
        var dbName = $"infra_test_{databaseName.ToLowerInvariant().Replace("-", "_")}";
        if (dbName.Length <= 63) return dbName;

        uint hash = 0;
        foreach (char c in databaseName)
        {
            hash = (hash << 5) - hash + c;
        }
        return "db_" + hash.ToString("x8") + "_" + dbName[^40..];
    }

    public static async Task SeedUserAsync(this ReeveDbContext dbContext, Guid userId)
    {
        if (await dbContext.Users.AnyAsync(u => u.Id == userId)) return;
        var user = new User(userId, $"user_{userId:N}", "Test User", null, UserStatus.Active, false);
        dbContext.Users.Add(user);
        await dbContext.SaveChangesAsync();
    }

    public static void SeedLogicalDevices(this ReeveDbContext dbContext, params Guid[] logicalDeviceIds)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var id in logicalDeviceIds)
        {
            var source = new DeviceSource(Guid.NewGuid(), $"seed_{id:N}", "Light", null, now);
            dbContext.LogicalDevices.Add(new LogicalDevice(id, "Light", $"Device {id:N}", null, source, now));
        }

        dbContext.SaveChanges();
    }

    public static void SeedUser(this ReeveDbContext dbContext, Guid userId)
    {
        if (dbContext.Users.Any(u => u.Id == userId)) return;
        var user = new User(userId, $"user_{userId:N}", "Test User", null, UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.SaveChanges();
    }

    public static async Task SeedWaitableTriggerAsync(
        this ReeveDbContext dbContext, Guid workflowId, Guid ownerId, Guid triggerId)
    {
        var automation = new Automation(Guid.NewGuid(), $"waitable_{triggerId:N}", null, workflowId, null,
            true, false, ownerId, DateTimeOffset.UtcNow);
        dbContext.Automations.Add(automation);
        dbContext.AutomationTriggers.Add(new AutomationTrigger(
            triggerId, automation.Id, "webhook", "{}", true, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();
    }

    public static void SeedHome(this ReeveDbContext dbContext, Guid homeId)
    {
        if (dbContext.Homes.Any(h => h.Id == homeId)) return;
        var home = new Home(homeId, "Test Home", DateTimeOffset.UtcNow);
        dbContext.Homes.Add(home);
        dbContext.SaveChanges();
    }

    public static void SeedRoom(this ReeveDbContext dbContext, Guid roomId, Guid homeId, string? name = null)
    {
        if (dbContext.Rooms.Any(r => r.Id == roomId)) return;
        dbContext.SeedHome(homeId);
        var room = new Room(roomId, homeId, name ?? $"Room_{roomId:N}", 0, "icon", DateTimeOffset.UtcNow);
        dbContext.Rooms.Add(room);
        dbContext.SaveChanges();
    }

    public static void SeedPluginInstance(this ReeveDbContext dbContext, Guid instanceId, string pluginTypeId = "test-plugin",
        string displayName = "Test Plugin")
    {
        if (dbContext.PluginInstances.Any(p => p.Id == instanceId)) return;
        var instance = new PluginInstance(instanceId, pluginTypeId, displayName, true, DateTimeOffset.UtcNow);
        dbContext.PluginInstances.Add(instance);
        dbContext.SaveChanges();
    }

    public static void SeedWorkflow(this ReeveDbContext dbContext, Workflow workflow)
    {
        if (dbContext.WorkflowStore().Workflows.Any(w => w.Id == workflow.Id)) return;

        var version = new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, 1, workflow.SeededDefinition(),
            workflow.SeededInputParameters(), workflow.SeededOutputParameters(),
            workflow.CreatedByUserId, workflow.CreatedAtUtc, isPublished: true, publishedAtUtc: workflow.CreatedAtUtc);

        dbContext.WorkflowStore().Workflows.Add(workflow);
        dbContext.WorkflowStore().SaveChanges();

        workflow.SetCurrentVersion(version, workflow.CreatedAtUtc);
        dbContext.WorkflowStore().WorkflowVersions.Add(version);
        dbContext.WorkflowStore().SaveChanges();
    }

    public static async Task SeedWorkflowAsync(this ReeveDbContext dbContext, Workflow workflow)
    {
        if (await dbContext.WorkflowStore().Workflows.AnyAsync(w => w.Id == workflow.Id)) return;

        var version = new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, 1, workflow.SeededDefinition(),
            workflow.SeededInputParameters(), workflow.SeededOutputParameters(),
            workflow.CreatedByUserId, workflow.CreatedAtUtc, isPublished: true, publishedAtUtc: workflow.CreatedAtUtc);

        dbContext.WorkflowStore().Workflows.Add(workflow);
        await dbContext.WorkflowStore().SaveChangesAsync();

        workflow.SetCurrentVersion(version, workflow.CreatedAtUtc);
        dbContext.WorkflowStore().WorkflowVersions.Add(version);
        await dbContext.WorkflowStore().SaveChangesAsync();
    }
}
