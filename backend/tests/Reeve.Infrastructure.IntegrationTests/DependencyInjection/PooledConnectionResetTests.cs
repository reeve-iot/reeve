using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.OrleansStore;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

[Collection("InfrastructureIntegration")]
public sealed class PooledConnectionResetTests
{
    public enum Store
    {
        Primary,
        Read,
        ReadReplica,
        ClusterInPrimary,
        ClusterOfItsOwn,
    }

    [Theory]
    [InlineData(Store.Primary)]
    [InlineData(Store.Read)]
    [InlineData(Store.ReadReplica)]
    [InlineData(Store.ClusterInPrimary)]
    [InlineData(Store.ClusterOfItsOwn)]
    public async Task A_connection_goes_back_to_the_pool_without_a_statement_that_clears_it(Store store)
    {
        var databaseName = $"pool_reset_{Guid.NewGuid():N}";
        await using (await TestDbContextFactory.CreateAsync(databaseName))
        {
        }

        await using var provider = BuildProvider(TestDbContextFactory.ConnectionStringForTestDatabase(databaseName), store);
        await using var pool = NpgsqlDataSource.Create(ConnectionStringOf(provider, store));

        var first = await MarkAsync(pool);
        var (second, mark) = await ReadMarkAsync(pool);

        second.Should().Be(first, "the pool hands the same session out again");
        mark.Should().Be("left", "nothing ran between the two callers");
    }

    private static async Task<int> MarkAsync(NpgsqlDataSource pool)
    {
        await using var command = pool.CreateCommand("SELECT pg_backend_pid(), set_config('reeve.mark', 'left', false)");
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<(int Session, string? Mark)> ReadMarkAsync(NpgsqlDataSource pool)
    {
        await using var command = pool.CreateCommand("SELECT pg_backend_pid(), current_setting('reeve.mark', true)");
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt32(0), await reader.IsDBNullAsync(1) ? null : reader.GetString(1));
    }

    private static string ConnectionStringOf(ServiceProvider provider, Store store)
    {
        using var scope = provider.CreateScope();
        return store switch
        {
            Store.Primary => scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Database.GetConnectionString()!,
            Store.Read or Store.ReadReplica => scope.ServiceProvider.GetRequiredService<ReeveReadDbContext>().Database.GetConnectionString()!,
            _ => scope.ServiceProvider.GetRequiredService<IOptions<OrleansDatabaseOptions>>().Value.ConnectionString!,
        };
    }

    private static ServiceProvider BuildProvider(string connectionString, Store store)
    {
        var pooled = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = true }.ConnectionString;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = pooled,
            ["ConnectionStrings:ReplicaDatabase"] = store == Store.ReadReplica ? pooled : null,
            ["ConnectionStrings:ClusterStore"] = store == Store.ClusterOfItsOwn ? pooled : null,
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.AddClusterServices(configuration);
        services.AddOrleansStore();
        return services.BuildServiceProvider();
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Tests";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public string EnvironmentName { get; set; } = Environments.Production;

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
    }
}
