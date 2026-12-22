using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class HandBuiltContextOptionsTests
{
    private static ServiceProvider Composed()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostApplicationLifetime>(new StubLifetime());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterServices(configuration);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task The_closure_lookups_workflow_context_reads_through_the_model_the_registration_built()
    {
        await using var provider = Composed();
        await using var scope = provider.CreateAsyncScope();
        var host = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var registered = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

        await using var lookup = WorkflowClosureLookup.WorkflowContextOver(host);

        ReferenceEquals(lookup.Model, registered.Model).Should().BeTrue("a context with options of its own builds a model of its own");
        lookup.Database.GetDbConnection().Should().BeSameAs(host.Database.GetDbConnection(), "the registered connection string gives way to the host's connection");
    }

    [Fact]
    public async Task The_closure_lookup_refuses_a_host_context_the_registration_did_not_build()
    {
        await using var handBuilt = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=unused").Options);

        var derive = () => WorkflowClosureLookup.WorkflowContextOver(handBuilt);

        derive.Should().Throw<InvalidOperationException>().WithMessage("*registration*");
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
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Production;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Directory.GetCurrentDirectory();
    }
}
