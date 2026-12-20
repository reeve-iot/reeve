using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.OrleansStore;
using Xunit;

namespace Reeve.Infrastructure.Tests.OrleansStore;

public sealed class OrleansDatabaseOptionsStartupTests
{
    private const string Primary = "Host=db;Port=5432;Database=reeve;Username=reeve;Password=p";
    private const string Separate = "Host=db;Port=5432;Database=reeve_cluster;Username=reeve_cluster;Password=q";

    private static ServiceProvider Provider(string? primary, string? cluster)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:PrimaryDatabase"] = primary,
            ["ConnectionStrings:Cluster"] = cluster,
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddOrleansStore();
        return services.BuildServiceProvider();
    }

    private static NpgsqlConnectionStringBuilder Resolved(ServiceProvider provider) =>
        new(provider.GetRequiredService<IOptions<OrleansDatabaseOptions>>().Value.ConnectionString);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Neither_connection_string_is_refused_with_the_operator_text(string? blank)
    {
        using var provider = Provider(blank, blank);

        var start = () => StartupOptionsValidation.ValidateAsync(provider);

        (await start.Should().ThrowAsync<Exception>())
            .Which.ToString().Should().Contain("Neither ConnectionStrings:Cluster nor ConnectionStrings:PrimaryDatabase is set");
    }

    [Fact]
    public async Task Without_a_cluster_connection_the_application_database_is_used_in_the_cluster_schema()
    {
        using var provider = Provider(Primary, null);

        await StartupOptionsValidation.ValidateAsync(provider);

        var resolved = Resolved(provider);
        resolved.Database.Should().Be("reeve");
        resolved.Username.Should().Be("reeve");
        resolved.Password.Should().Be("p");
        resolved.SearchPath.Should().Be("cluster");
    }

    [Fact]
    public async Task A_cluster_connection_names_another_database_and_the_same_schema()
    {
        using var provider = Provider(Primary, Separate);

        await StartupOptionsValidation.ValidateAsync(provider);

        var resolved = Resolved(provider);
        resolved.Database.Should().Be("reeve_cluster");
        resolved.Username.Should().Be("reeve_cluster");
        resolved.SearchPath.Should().Be("cluster");
    }

    [Fact]
    public async Task A_cluster_connection_may_name_the_application_database()
    {
        using var provider = Provider(Primary, Primary.Replace("Password=p", "Password=other", StringComparison.Ordinal));

        await StartupOptionsValidation.ValidateAsync(provider);

        Resolved(provider).Database.Should().Be("reeve");
    }

    [Fact]
    public async Task A_search_path_in_the_configured_string_is_replaced_by_the_cluster_schema()
    {
        using var provider = Provider(Primary + ";Search Path=public", null);

        await StartupOptionsValidation.ValidateAsync(provider);

        Resolved(provider).SearchPath.Should().Be("cluster");
    }

    [Fact]
    public async Task A_cluster_connection_without_a_password_is_refused_and_never_borrows_the_application_password()
    {
        using var provider = Provider(Primary, "Host=db;Port=5432;Database=reeve_cluster;Username=reeve_cluster");

        var start = () => StartupOptionsValidation.ValidateAsync(provider);

        (await start.Should().ThrowAsync<Exception>())
            .Which.ToString().Should().Contain("Cluster:Password is not set").And.Contain("never borrows");
    }
}
