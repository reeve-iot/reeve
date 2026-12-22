using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class MigrateOnlyCompositionTests
{
    private static ServiceProvider Built(
        string? redisConnectionString, string environmentName, params (string Key, string Value)[] extra) =>
        Built(redisConnectionString, environmentName, new ServiceProviderOptions(), extra);

    private static ServiceProvider Built(
        string? redisConnectionString, string environmentName, ServiceProviderOptions providerOptions,
        params (string Key, string Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
        };
        if (redisConnectionString is not null)
        {
            settings["Redis:ConnectionString"] = redisConnectionString;
        }
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostApplicationLifetime, StubLifetime>();
        services.AddInfrastructure(configuration, new StubEnvironment { EnvironmentName = environmentName });
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterServices(configuration);
        return services.BuildServiceProvider(providerOptions);
    }

    [Theory]
    [InlineData("127.0.0.1:1,connectTimeout=100", "Development")]
    [InlineData(null, "Production")]
    public async Task The_database_initializer_and_both_contexts_it_migrates_resolve_without_redis(
        string? redisConnectionString, string environmentName)
    {
        await using var provider = Built(redisConnectionString, environmentName);
        await using var scope = provider.CreateAsyncScope();

        var resolve = () =>
        {
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            scope.ServiceProvider.GetRequiredService<ReeveDatabaseInitializer>();
            scope.ServiceProvider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext>();
            scope.ServiceProvider.GetRequiredService<DataProtectionKeyBootstrapper>();
            scope.ServiceProvider.GetRequiredService<ReeveWorkflow.Core.Compilation.WorkflowCompilationService>();
            scope.ServiceProvider.GetRequiredService<ReeveWorkflow.Core.Hosting.IWorkflowAuditSink>();
            scope.ServiceProvider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.IWorkflowSchemaMigrator>();
        };

        resolve.Should().NotThrow("a migration that needs Redis fails the PreSync hook and blocks every deploy");
    }

    [Fact]
    public void Container_validation_finds_no_service_that_needs_redis_claims_on_a_migration_only_host()
    {
        var validating = new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true };

        var build = () => Built(null, "Development", validating).Dispose();

        var failure = Record.Exception(build);
        var claimsFailures = (failure as AggregateException)?.InnerExceptions.Select(e => e.Message)
            .Where(message => message.Contains("IRedisClaims", StringComparison.Ordinal)).ToArray() ?? [];
        claimsFailures.Should().BeEmpty("the migration job has no Redis claims, and no registration may demand them at build");
    }

    [Fact]
    public void A_rate_limiting_key_the_host_does_not_read_does_not_stop_the_migration()
    {
        using var provider = Built(
            "127.0.0.1:1,connectTimeout=100", "Development", ("RateLimiting:Unread", "InProcess"));
        using var scope = provider.CreateScope();

        var resolve = () =>
        {
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            scope.ServiceProvider.GetRequiredService<ReeveDatabaseInitializer>();
            scope.ServiceProvider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext>();
            scope.ServiceProvider.GetRequiredService<DataProtectionKeyBootstrapper>();
        };

        resolve.Should().NotThrow("a key the host does not read is ignored");
    }

    private sealed class StubLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = System.IO.Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = System.IO.Directory.GetCurrentDirectory();
    }
}
