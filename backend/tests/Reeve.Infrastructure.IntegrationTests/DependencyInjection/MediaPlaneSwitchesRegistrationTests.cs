using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.DependencyInjection;
using StackExchange.Redis;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class MediaPlaneSwitchesRegistrationTests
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
        };

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var environment = new StubEnvironment();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(environment);
        services.AddInfrastructure(configuration, environment);
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterServices(configuration);
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());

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

    [Fact]
    public void The_same_switches_instance_serves_every_caller()
    {
        using var provider = BuildProvider();
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();

        first.ServiceProvider.GetRequiredService<MediaPlaneSwitches>()
            .Should().BeSameAs(second.ServiceProvider.GetRequiredService<MediaPlaneSwitches>());
    }

    [Fact]
    public void The_sweep_that_reconciles_the_holds_resolves()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IMediaPlanePathSweep>().Should().NotBeNull();
    }
}
