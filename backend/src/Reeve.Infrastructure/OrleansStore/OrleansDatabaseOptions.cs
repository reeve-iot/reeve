using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Infrastructure.Startup;

namespace Reeve.Infrastructure.OrleansStore;

public sealed class OrleansDatabaseOptions
{
    public const string ConnectionStringName = "ClusterStore";

    public const string PrimaryConnectionStringName = "PrimaryDatabase";

    public const string SchemaName = "cluster";

    public const int DerivedMaxPoolSize = 10;

    public string? ConnectionString { get; set; }

    public static string InSchema(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = SchemaName, NoResetOnClose = true }.ConnectionString;

    public static string DerivedFromPrimary(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(InSchema(connectionString)) { MaxPoolSize = DerivedMaxPoolSize, GssEncryptionMode = GssEncryptionMode.Disable };
        builder.MinPoolSize = Math.Min(builder.MinPoolSize, DerivedMaxPoolSize);
        return builder.ConnectionString;
    }
}

public static class OrleansStoreServiceCollectionExtensions
{
    public static IServiceCollection AddOrleansStore(this IServiceCollection services)
    {
        services.AddOptions<OrleansDatabaseOptions>()
            .Configure<IConfiguration>((options, configuration) =>
            {
                var own = configuration.GetConnectionString(OrleansDatabaseOptions.ConnectionStringName);
                var primary = configuration.GetConnectionString(OrleansDatabaseOptions.PrimaryConnectionStringName);
                options.ConnectionString = !string.IsNullOrWhiteSpace(own)
                    ? OrleansDatabaseOptions.InSchema(own)
                    : string.IsNullOrWhiteSpace(primary) ? null : OrleansDatabaseOptions.DerivedFromPrimary(primary);
            });
        services.AddSingleton<LiveBackends>();
        services.AddSingleton<SchemaCheck>();
        services.AddSingleton<OrleansStoreInstaller>();
        return services;
    }
}
