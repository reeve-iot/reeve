using AwesomeAssertions;
using FlexLabs.EntityFrameworkCore.Upsert.Runners;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

[Collection("InfrastructureIntegration")]
public sealed class ReadContextModelSharingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_read_context_queries_through_the_model_the_primary_built(bool replicaConfigured)
    {
        var databaseName = $"read_model_{Guid.NewGuid():N}";
        var homeId = Guid.NewGuid();
        await using (var seed = await TestDbContextFactory.CreateAsync(databaseName))
        {
            seed.SeedHome(homeId);
        }

        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(databaseName);
        await using var provider = BuildProvider(connectionString, replicaConfigured);
        await using var scope = provider.CreateAsyncScope();
        var primary = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var read = scope.ServiceProvider.GetRequiredService<ReeveReadDbContext>();

        ReferenceEquals(read.Model, primary.Model).Should().BeTrue("the read context must not build a model of its own");
        ReferenceEquals(read.GetService<IDesignTimeModel>().Model, primary.GetService<IDesignTimeModel>().Model)
            .Should().BeTrue("the design-time model is cached next to the runtime one");

        var home = await read.Homes.SingleAsync(h => h.Id == homeId);
        home.Name.Should().Be("Test Home");
        read.ChangeTracker.Entries().Should().BeEmpty("the read context stays a no-tracking view");
    }

    [Fact]
    public async Task Every_product_context_upserts_through_the_runner_that_declares_the_write()
    {
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase($"upsert_runner_{Guid.NewGuid():N}");
        await using var provider = BuildProvider(connectionString, replicaConfigured: false);
        await using var scope = provider.CreateAsyncScope();
        DbContext[] contexts =
        [
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>(),
            scope.ServiceProvider.GetRequiredService<ReeveReadDbContext>(),
            scope.ServiceProvider.GetRequiredService<WorkflowDbContext>(),
            scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>(),
        ];

        foreach (var context in contexts)
        {
            context.GetService<IEnumerable<IUpsertCommandRunner>>()
                .Last(runner => runner.Supports(context.Database.ProviderName!))
                .Should().BeOfType<ConfigUpsertCommandRunner>($"{context.GetType().Name} is a product context");
        }
    }

    private static ServiceProvider BuildProvider(string connectionString, bool replicaConfigured)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = connectionString,
            ["REPLICA_ID"] = "test-replica",
            ["ConnectionStrings:ReplicaDatabase"] = replicaConfigured ? connectionString : null,
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
        };

        var services = new ServiceCollection();
        services.AddLogging();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.AddClusterServices(configuration);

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
