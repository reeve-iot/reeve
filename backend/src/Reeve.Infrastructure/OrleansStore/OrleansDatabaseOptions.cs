using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Reeve.Infrastructure.OrleansStore;

public sealed class OrleansDatabaseOptions
{
    public const string ConnectionStringName = "Cluster";

    public const string PrimaryConnectionStringName = "PrimaryDatabase";

    public const string SchemaName = "cluster";

    public string? ConnectionString { get; set; }

    public static string InSchema(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = SchemaName }.ConnectionString;
}

public sealed class OrleansDatabaseOptionsValidator(IConfiguration configuration) : IValidateOptions<OrleansDatabaseOptions>
{
    public const string MissingText =
        "Neither ConnectionStrings:Cluster nor ConnectionStrings:PrimaryDatabase is set. Reeve keeps the state of its plugin pools' "
        + "clusters in the schema 'cluster' of a PostgreSQL database: set ConnectionStrings:PrimaryDatabase, which the cluster store "
        + "uses unless ConnectionStrings:Cluster names another database.";

    public const string PasswordText =
        "ConnectionStrings:Cluster has no password and Cluster:Password is not set. The cluster database has credentials of its own "
        + "and never borrows the application database's: put the password in the connection string, or set Cluster:Password "
        + "(the environment variable Cluster__Password, or Cluster__Password_FILE or Cluster__Password_REF).";

    public ValidateOptionsResult Validate(string? name, OrleansDatabaseOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            return ValidateOptionsResult.Fail(MissingText);
        }

        var separate = !string.IsNullOrWhiteSpace(configuration.GetConnectionString(OrleansDatabaseOptions.ConnectionStringName));
        return separate && string.IsNullOrEmpty(new NpgsqlConnectionStringBuilder(options.ConnectionString).Password)
            ? ValidateOptionsResult.Fail(PasswordText)
            : ValidateOptionsResult.Success;
    }
}

public static class OrleansStoreServiceCollectionExtensions
{
    public static IServiceCollection AddOrleansStore(this IServiceCollection services)
    {
        services.AddSingleton<IValidateOptions<OrleansDatabaseOptions>, OrleansDatabaseOptionsValidator>();
        services.AddOptions<OrleansDatabaseOptions>()
            .Configure<IConfiguration>((options, configuration) =>
            {
                var text = configuration.GetConnectionString(OrleansDatabaseOptions.ConnectionStringName) is { } own
                    && !string.IsNullOrWhiteSpace(own)
                    ? own
                    : configuration.GetConnectionString(OrleansDatabaseOptions.PrimaryConnectionStringName);
                options.ConnectionString = string.IsNullOrWhiteSpace(text) ? null : OrleansDatabaseOptions.InSchema(text);
            })
            .ValidateOnStart();
        services.AddSingleton<OrleansStoreInstaller>();
        return services;
    }
}
