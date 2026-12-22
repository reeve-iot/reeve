using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Outage;
using NSubstitute;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class SessionOutageRegistrationTests
{
    [Fact]
    public async Task The_presence_sweep_unit_builds_with_the_pass_and_its_scoped_readers_resolve()
    {
        var services = Registered();
        await using var provider = services.BuildServiceProvider();

        services.Should().ContainSingle(d => d.ImplementationInstance is ReeveUnitKind
            && ((ReeveUnitKind)d.ImplementationInstance).Kind == WorkloadPresenceSweepOwnedUnit.Key);
        provider.GetRequiredService<WorkloadPresenceSweepOwnedUnit>().Should().NotBeNull();
        provider.GetRequiredService<ISessionOutagePass>().Should().BeOfType<SessionOutagePass>();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IAdapterSessionPresence>().Should().BeOfType<AdapterSessionPresence>();
        scope.ServiceProvider.GetRequiredService<IPluginInstanceRoster>().Should().BeOfType<EfPluginInstanceRoster>();
        scope.ServiceProvider.GetRequiredService<IPluginInstanceOutage>().Should().BeOfType<PluginInstanceOutage>();
    }

    private static ServiceCollection Registered()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Workflow:Engine:ReplicaId"] = "registration-test-replica",
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1,abortConnect=false,connectTimeout=100",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.AddSingleton<Reeve.Application.Bootstrap.ISafeModeState>(new NotSafeMode());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterCapture(configuration);
        return services;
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
