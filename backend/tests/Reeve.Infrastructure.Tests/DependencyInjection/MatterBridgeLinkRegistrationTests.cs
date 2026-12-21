using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Integrations.MatterBridge;
using StackExchange.Redis;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class MatterBridgeLinkRegistrationTests
{
    [Fact]
    public void The_gate_the_host_binds_is_the_unit_the_library_runs()
    {
        var services = Registered();

        services.Should().ContainSingle(descriptor =>
            descriptor.ImplementationInstance is ReeveUnitKind
            && ((ReeveUnitKind)descriptor.ImplementationInstance).Kind == MatterBridgeLinkOwnedUnit.Key
            && ((ReeveUnitKind)descriptor.ImplementationInstance).Unit == typeof(MatterBridgeLinkOwnedUnit));

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IMatterBridgeLinkGate>().Should().BeSameAs(provider.GetRequiredService<MatterBridgeLinkOwnedUnit>());
    }

    [Fact]
    public void The_client_builds_without_resolving_the_ask()
    {
        using var provider = Registered().BuildServiceProvider();

        provider.GetRequiredService<IMatterBridgeLinkClient>().Should().BeOfType<MatterBridgeLinkClient>(
            "the client only wraps the ask lazily, so a job handler reaching it cannot close a start-time cycle");
    }

    private static ServiceCollection Registered()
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
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.AddSingleton(Substitute.For<Reeve.Application.Bootstrap.ISafeModeState>());
        return services;
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Directory.GetCurrentDirectory();
    }
}
