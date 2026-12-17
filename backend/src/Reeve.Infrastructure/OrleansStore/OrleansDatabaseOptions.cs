using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Reeve.Infrastructure.OrleansStore;

public sealed class OrleansDatabaseOptions
{
    public const string ConnectionStringName = "Orleans";

    public string? ConnectionString { get; set; }
}

public sealed class OrleansDatabaseOptionsValidator(IConfiguration configuration) : IValidateOptions<OrleansDatabaseOptions>
{
    public const string MissingText =
        "ConnectionStrings:Orleans is required. Reeve keeps its plugin pools' Orleans clusters in a database of its own, "
        + "never in the application database. On the same PostgreSQL server create a role and a database for it: "
        + "CREATE ROLE reeve_orleans LOGIN PASSWORD '<password>'; CREATE DATABASE reeve_orleans OWNER reeve_orleans TEMPLATE template0; "
        + "then set ConnectionStrings:Orleans (the environment variable ConnectionStrings__Orleans) to a connection "
        + "string for that role and database.";

    public const string PasswordText =
        "ConnectionStrings:Orleans has no password and Orleans:Password is not set. The Orleans role has credentials of its own "
        + "and never borrows the application database's: put the password in the connection string, or set Orleans:Password "
        + "(the environment variable Orleans__Password, or Orleans__Password_FILE or Orleans__Password_REF).";

    public const string SharedText =
        "ConnectionStrings:Orleans names the application database. The Orleans store is dropped and recreated when "
        + "Reeve or Orleans is upgraded, so it needs a database of its own: create another database with its own role "
        + "on the same PostgreSQL server and point ConnectionStrings:Orleans at it.";

    public ValidateOptionsResult Validate(string? name, OrleansDatabaseOptions options) => options.ConnectionString switch
    {
        var text when string.IsNullOrWhiteSpace(text) => ValidateOptionsResult.Fail(MissingText),
        { } text when string.IsNullOrEmpty(new NpgsqlConnectionStringBuilder(text).Password) => ValidateOptionsResult.Fail(PasswordText),
        { } text when IsApplicationDatabase(text) => ValidateOptionsResult.Fail(SharedText),
        _ => ValidateOptionsResult.Success,
    };

    private bool IsApplicationDatabase(string text) =>
        configuration.GetConnectionString("PrimaryDatabase") is { Length: > 0 } primary
        && Identify(primary) == Identify(text);

    private static (string Host, int Port, string Database) Identify(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        return (builder.Host?.ToUpperInvariant() ?? string.Empty, builder.Port, builder.Database?.ToUpperInvariant() ?? string.Empty);
    }
}

public static class OrleansStoreServiceCollectionExtensions
{
    public static IServiceCollection AddOrleansStore(this IServiceCollection services)
    {
        services.AddSingleton<IValidateOptions<OrleansDatabaseOptions>, OrleansDatabaseOptionsValidator>();
        services.AddOptions<OrleansDatabaseOptions>()
            .Configure<IConfiguration>((options, configuration) =>
                options.ConnectionString = configuration.GetConnectionString(OrleansDatabaseOptions.ConnectionStringName))
            .ValidateOnStart();
        services.AddSingleton<OrleansStoreInstaller>();
        return services;
    }
}
