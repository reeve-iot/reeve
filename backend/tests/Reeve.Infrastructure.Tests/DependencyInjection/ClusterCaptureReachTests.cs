using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class ClusterCaptureReachTests
{
    private static ServiceProvider ComposedWithoutTheClusterLibrary()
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
        return services.BuildServiceProvider();
    }

    [Fact]
    public void The_workflow_context_refuses_to_build_without_the_cluster_library()
    {
        using var provider = ComposedWithoutTheClusterLibrary();
        using var scope = provider.CreateScope();

        var build = () => scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

        build.Should().Throw<InvalidOperationException>().WithMessage("*ClusterCaptureInterceptor*");
    }

    [Fact]
    public void A_primary_context_refuses_to_build_without_the_cluster_library()
    {
        using var provider = ComposedWithoutTheClusterLibrary();
        using var scope = provider.CreateScope();

        var build = () => scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        build.Should().Throw<InvalidOperationException>().WithMessage("*ClusterCaptureInterceptor*");
    }

    [Fact]
    public void The_object_storage_gate_context_refuses_to_build_without_the_cluster_library()
    {
        using var provider = ComposedWithoutTheClusterLibrary();

        var build = () => provider.GetRequiredService<IDbContextFactory<ObjectStorageGateDbContext>>().CreateDbContext();

        build.Should().Throw<InvalidOperationException>().WithMessage("*ClusterCaptureInterceptor*");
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
