using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Workloads.Consent;
using NSubstitute;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class WorkloadConsentRegistrationTests
{
    private static ServiceCollection Registered()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = LaneRedis.CompositionConnectionString,
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterServices(configuration);
        return services;
    }

    [Fact]
    public void Consent_is_recorded_on_the_plugin_grants_one_store_per_scope()
    {
        Registered().Should().ContainSingle(d =>
            d.ServiceType == typeof(IDeploymentConsentStore) && d.Lifetime == ServiceLifetime.Scoped);

        using var scope = Registered().BuildServiceProvider().CreateScope();

        scope.ServiceProvider.GetRequiredService<IDeploymentConsentStore>().Should()
            .BeOfType<GrantDeploymentConsentStore>();
    }

    [Fact]
    public void The_consent_enforcer_and_the_edit_gate_resolve()
    {
        using var scope = Registered().BuildServiceProvider().CreateScope();

        scope.ServiceProvider.GetRequiredService<IWorkloadConsentEnforcer>().Should().BeOfType<WorkloadConsentEnforcer>();
        scope.ServiceProvider.GetRequiredService<IWorkloadParameterEditGate>().Should().BeOfType<WorkloadParameterEditGate>();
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
