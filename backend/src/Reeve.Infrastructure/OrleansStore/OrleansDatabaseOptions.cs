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

    public string? ConnectionString { get; set; }

    public static string InSchema(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = SchemaName }.ConnectionString;
}

public static class OrleansStoreServiceCollectionExtensions
{
    public static IServiceCollection AddOrleansStore(this IServiceCollection services)
    {
        services.AddOptions<OrleansDatabaseOptions>()
            .Configure<IConfiguration>((options, configuration) =>
            {
                var text = configuration.GetConnectionString(OrleansDatabaseOptions.ConnectionStringName) is { } own
                    && !string.IsNullOrWhiteSpace(own)
                    ? own
                    : configuration.GetConnectionString(OrleansDatabaseOptions.PrimaryConnectionStringName);
                options.ConnectionString = string.IsNullOrWhiteSpace(text) ? null : OrleansDatabaseOptions.InSchema(text);
            });
        services.AddSingleton<LiveBackends>();
        services.AddSingleton<SchemaCheck>();
        services.AddSingleton<OrleansStoreInstaller>();
        return services;
    }
}
