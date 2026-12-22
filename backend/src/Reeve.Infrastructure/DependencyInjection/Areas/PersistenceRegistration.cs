using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Locks;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterPostgresOptions(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<PostgresOptions>()
            .Bind(configuration.GetSection(PostgresOptions.SectionName))
            .ValidateAnnotations<PostgresOptions, PostgresOptionsAnnotationsValidator>(PostgresOptions.SectionName)
            .ValidateOnStart();
    }

    private static void RegisterDemoOptions(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<DemoModeOptions>()
            .Bind(configuration.GetSection(DemoModeOptions.SectionName));
    }

    private static void RegisterDatabaseStartup(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<DatabaseStartupOptions>()
            .Bind(configuration.GetSection(DatabaseStartupOptions.SectionName));
    }

    private static void RefuseMissingStartupSettings(IConfiguration configuration, bool migrateOnly)
    {
        var bootstrapAdminOptions = configuration.GetSection(BootstrapAdminOptions.SectionName).Get<BootstrapAdminOptions>();
        if (string.IsNullOrWhiteSpace(bootstrapAdminOptions?.InitialPassword))
        {
            throw new InvalidOperationException("BootstrapAdmin:InitialPassword must be configured.");
        }

        if (configuration.GetConnectionString("PrimaryDatabase") is null)
        {
            throw new InvalidOperationException("Connection string 'PrimaryDatabase' is not configured.");
        }

        if (!migrateOnly && string.IsNullOrWhiteSpace(configuration[$"{JwtOptions.SectionName}:SigningKey"]))
        {
            throw new InvalidOperationException("Authentication:Jwt:SigningKey must be configured.");
        }

        var oidcOptions = configuration.GetSection(OidcOptions.SectionName).Get<OidcOptions>() ?? new OidcOptions();

        if (!migrateOnly && string.IsNullOrWhiteSpace(oidcOptions.StateSigningKey))
        {
            throw new InvalidOperationException("Authentication:Oidc:StateSigningKey must be configured.");
        }
    }

    private static string RegisterPrimaryDatabase(IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("PrimaryDatabase")
            ?? throw new InvalidOperationException("Connection string 'PrimaryDatabase' is not configured.");
        var npgsqlBuilder = Persistence.PrimaryConnectionString.Bound(configuration, connectionString);
        var boundConnectionString = npgsqlBuilder.ConnectionString;

        void ConfigurePrimaryContext(IServiceProvider serviceProvider, DbContextOptionsBuilder options, string connection)
        {
            options.UseNpgsql(connection, npgsqlOptions =>
            {
                npgsqlOptions.CommandTimeout(configuration.GetValue<int?>(CommandTimeoutConfigKey) ?? 30);
                npgsqlOptions.MigrationsAssembly(typeof(ReeveDbContext).Assembly.FullName);
            }).UseTimescaleDb()
            .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, Persistence.ReeveModelCacheKeyFactory>()
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning));

            var interceptors = serviceProvider.GetServices<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>().ToArray();
            if (interceptors.Length > 0)
            {
                options.AddInterceptors(interceptors);
            }

            options.UseReeveClusterCapture(serviceProvider);
        }

        services.AddDbContextPool<ReeveDbContext>((serviceProvider, options) =>
            ConfigurePrimaryContext(serviceProvider, options, boundConnectionString));

        var objectStoragePool = new NpgsqlConnectionStringBuilder(boundConnectionString)
        {
            MaxPoolSize = configuration.GetValue<int?>("Database:ObjectStoragePool:MaxSize") ?? 8,
            ApplicationName = (string.IsNullOrEmpty(npgsqlBuilder.ApplicationName) ? "reeve" : npgsqlBuilder.ApplicationName)
                + "-object-storage",
        };
        services.AddPooledDbContextFactory<ObjectStorageGateDbContext>((serviceProvider, options) =>
            ConfigurePrimaryContext(serviceProvider, options, objectStoragePool.ConnectionString));

        return boundConnectionString;
    }

    private static void RegisterReadDatabase(IServiceCollection services, IConfiguration configuration, string boundConnectionString)
    {
        var replicaConnectionString = configuration.GetConnectionString("ReplicaDatabase");
        string readConnectionString;
        if (string.IsNullOrWhiteSpace(replicaConnectionString))
        {
            readConnectionString = boundConnectionString;
        }
        else
        {
            var primary = new NpgsqlConnectionStringBuilder(boundConnectionString);
            var replicaPoolMaxSize = configuration.GetValue<int?>("Database:ReplicaPool:MaxSize") ?? primary.MaxPoolSize;
            readConnectionString = new NpgsqlConnectionStringBuilder(replicaConnectionString)
            {
                MaxPoolSize = replicaPoolMaxSize,
                ConnectionIdleLifetime = 300,
                Timeout = primary.Timeout,
            }.ConnectionString;
        }

        services.AddDbContextPool<ReeveReadDbContext>((serviceProvider, options) =>
        {
            options.UseNpgsql(readConnectionString, npgsqlOptions =>
            {
                npgsqlOptions.CommandTimeout(configuration.GetValue<int?>(CommandTimeoutConfigKey) ?? 30);
            }).UseTimescaleDb()
            .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, Persistence.ReeveModelCacheKeyFactory>()
            .UseQueryTrackingBehavior(Microsoft.EntityFrameworkCore.QueryTrackingBehavior.NoTracking)
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning));

            var readInterceptors = serviceProvider.GetServices<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>().ToArray();
            if (readInterceptors.Length > 0)
            {
                options.AddInterceptors(readInterceptors);
            }
            options.UseReeveClusterCapture(serviceProvider);
        });

        services.AddSingleton<Reeve.Infrastructure.Cluster.Generations.ReconcileDbContextFactory>();
    }

    private static void RegisterDatabaseSeeding(IServiceCollection services)
    {
        services.AddScoped<ReeveDatabaseInitializer>();
        services.AddScoped<DataProtectionKeyBootstrapper>();
        services.AddScoped<DemoSeed>();
        services.AddScoped<Reeve.Infrastructure.Persistence.SeedData.DemoContent.DemoContentBuilder>();
        services.AddScoped<Reeve.Infrastructure.Plugins.IDemoContentSeeder, Reeve.Infrastructure.Plugins.VirtualDevicesDemoContentSeeder>();
        services.AddScoped<Reeve.Infrastructure.Plugins.IDemoWorkloadPreflight, Reeve.Infrastructure.Plugins.DemoWorkloadPreflight>();
        services.AddScoped<Reeve.Infrastructure.Plugins.IDemoContentPreflight, Reeve.Infrastructure.Plugins.DemoContentPreflight>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.IDemoContentSeedRuns, Reeve.Infrastructure.Plugins.DemoContentSeedRuns>();
        services.AddReeveUnit<Reeve.Infrastructure.Plugins.DemoContentSeedOwnedUnit>(
            Reeve.Infrastructure.Plugins.DemoContentSeedRuns.Kind, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddClusterCommandHandler<Reeve.Infrastructure.Plugins.DemoContentSeedCommandHandler>(
            Reeve.Infrastructure.Plugins.DemoContentSeedRuns.Kind, Reeve.Cluster.InDoubtPolicy.ReRun);
        services.AddHostedService<Reeve.Infrastructure.Plugins.DemoModeContentHostedService>();
        services.AddSingleton<IBootLockProvider, BootLock>();
    }

    private const string CommandTimeoutConfigKey = "Database:CommandTimeoutSeconds";
}
