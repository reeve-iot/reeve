using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Providers.Docker;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class DockerAutoDetectRegistrationTests
{
    [Fact]
    public async Task Automatic_can_pick_docker_on_a_single_backend_and_never_on_a_clustered_one()
    {
        await using var single = Compose(clustered: false);
        await using var clustered = Compose(clustered: true);

        single.GetServices<IWorkloadProviderAutoDetect>().Select(a => a.Provider).Should().Contain(DockerProvider.Id);
        clustered.GetServices<IWorkloadProviderAutoDetect>().Select(a => a.Provider).Should().NotContain(DockerProvider.Id);
    }

    private static ServiceProvider Compose(bool clustered)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Coordination:Clustered"] = clustered ? "true" : "false",
            ["Workflow:Engine:ReplicaId"] = "registration-test-replica",
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1,abortConnect=false,connectTimeout=100",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<Reeve.Application.Bootstrap.ISafeModeState>(new NotSafeMode());
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.AddClusterCapture(configuration);
        return services.BuildServiceProvider();
    }

    private sealed class NotSafeMode : Reeve.Application.Bootstrap.ISafeModeState
    {
        public bool IsActive => false;

        public string? Reason => null;

        public bool IsAutoEngaged => false;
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
