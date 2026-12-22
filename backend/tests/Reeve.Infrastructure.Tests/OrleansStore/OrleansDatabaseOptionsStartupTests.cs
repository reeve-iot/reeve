using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Infrastructure.OrleansStore;
using Xunit;

namespace Reeve.Infrastructure.Tests.OrleansStore;

public sealed class OrleansDatabaseOptionsStartupTests
{
    private const string Primary = "Host=db;Port=5432;Database=reeve;Username=reeve;Password=p";
    private const string Separate = "Host=db;Port=5432;Database=reeve_cluster_store;Username=reeve_cluster_store;Password=q";

    private static ServiceProvider Provider(string? primary, string? cluster)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:PrimaryDatabase"] = primary,
            ["ConnectionStrings:ClusterStore"] = cluster,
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

    [Fact]
    public void Without_a_cluster_store_connection_the_application_database_is_used_in_the_cluster_schema()
    {
        using var provider = Provider(Primary, null);

        var resolved = Resolved(provider);
        resolved.Database.Should().Be("reeve");
        resolved.Username.Should().Be("reeve");
        resolved.Password.Should().Be("p");
        resolved.SearchPath.Should().Be("cluster");
    }

    [Fact]
    public void A_cluster_store_connection_names_another_database_and_the_same_schema()
    {
        using var provider = Provider(Primary, Separate);

        var resolved = Resolved(provider);
        resolved.Database.Should().Be("reeve_cluster_store");
        resolved.Username.Should().Be("reeve_cluster_store");
        resolved.SearchPath.Should().Be("cluster");
    }

    [Fact]
    public void A_cluster_store_connection_may_name_the_application_database()
    {
        using var provider = Provider(Primary, Primary.Replace("Password=p", "Password=other", StringComparison.Ordinal));

        Resolved(provider).Database.Should().Be("reeve");
    }

    [Theory]
    [InlineData("")]
    [InlineData(";Maximum Pool Size=100")]
    [InlineData(";Minimum Pool Size=20;Maximum Pool Size=50")]
    public void A_connection_taken_from_the_application_database_has_a_small_pool(string poolSettings)
    {
        using var provider = Provider(Primary + poolSettings, null);

        var resolved = Resolved(provider);
        resolved.MaxPoolSize.Should().Be(10);
        resolved.MinPoolSize.Should().BeLessThanOrEqualTo(10);
    }

    [Theory]
    [InlineData("", 100)]
    [InlineData(";Maximum Pool Size=42", 42)]
    public void A_cluster_store_connection_keeps_its_own_pool_size(string poolSettings, int expected)
    {
        using var provider = Provider(Primary, Separate + poolSettings);

        Resolved(provider).MaxPoolSize.Should().Be(expected);
    }

    [Fact]
    public void A_search_path_in_the_configured_string_is_replaced_by_the_cluster_schema()
    {
        using var provider = Provider(Primary + ";Search Path=public", null);

        Resolved(provider).SearchPath.Should().Be("cluster");
    }
}
