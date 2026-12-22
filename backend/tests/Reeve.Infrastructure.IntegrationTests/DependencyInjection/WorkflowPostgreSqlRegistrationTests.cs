using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class WorkflowPostgreSqlRegistrationTests
{
    private static ServiceProvider BuildProvider()
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = LaneRedis.CompositionConnectionString,
        };

        var services = new ServiceCollection();
        services.AddLogging();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterServices(configuration);

        return services.BuildServiceProvider();
    }

    private static string[] TimescaleAnnotations(IModel model) =>
    [
        .. model.GetEntityTypes()
            .Single(entity => entity.ClrType.Name == "WorkflowExecutionStep")
            .GetAnnotations()
            .Select(annotation => $"{annotation.Name} = {annotation.Value}")
            .Where(line => line.StartsWith("TimescaleDB:", StringComparison.Ordinal))
            .OrderBy(line => line, StringComparer.Ordinal)
    ];

    [Fact]
    public void Only_one_context_this_application_builds_describes_the_table_at_all()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        var library = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>()
            .GetService<IDesignTimeModel>().Model;
        var host = scope.ServiceProvider.GetRequiredService<ReeveDbContext>()
            .GetService<IDesignTimeModel>().Model;

        Describers(library).Should().Equal("WorkflowExecutionStep");
        Describers(host).Should().BeEmpty("ReeveDbContext stopped mapping the workflow tables in 4.2.0");

        static string[] Describers(IModel model) =>
        [
            .. model.GetEntityTypes()
                .Where(entity => entity.ClrType.Name == "WorkflowExecutionStep")
                .Select(entity => entity.ClrType.Name)
        ];
    }

    [Fact]
    public void And_that_is_a_hypertable_on_the_started_at_column_with_neither_policy()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        var library = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>()
            .GetService<IDesignTimeModel>().Model;

        TimescaleAnnotations(library).Should().Equal(
            "TimescaleDB:IsHypertable = True",
            "TimescaleDB:MigrateData = True",
            "TimescaleDB:TimeColumnName = StartedAt");
    }

    [Fact]
    public void The_library_schema_migrator_is_registered_for_the_boot_to_run_before_the_host_chain()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        var resolve = () => scope.ServiceProvider.GetRequiredService<IWorkflowSchemaMigrator>();

        resolve.Should().NotThrow();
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
