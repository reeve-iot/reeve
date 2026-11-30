using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class ObservationSessionFactoryRegistrationTests
{
    private static ServiceProvider BuildProvider(bool clustered)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Coordination:Clustered"] = clustered ? "true" : "false",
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
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddClusterCapture(configuration);
        services.AddPermissivePluginGenerationGuard();
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static Task<IObservationSession> CreateAsync(IServiceProvider provider) =>
        provider.GetRequiredService<IObservationSessionFactory>().CreateAsync(
            new ObservationRegistration(Guid.NewGuid(), Guid.NewGuid(), TimeProvider.System.GetTimestamp(), null),
            _ => Task.FromResult(true), _ => Task.CompletedTask, CancellationToken.None);

    [Fact]
    public async Task A_single_replica_host_gets_the_no_op_session_and_never_creates_the_observation_connection()
    {
        await using var provider = BuildProvider(clustered: false);

        var registration = await provider.GetRequiredService<IObservationSessionFactory>()
            .ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), TimeProvider.System.GetTimestamp(), CancellationToken.None);
        var session = await CreateAsync(provider);

        registration.Generation.Should().BeNull();
        session.Should().BeSameAs(NoObservationSession.Instance);
        provider.GetRequiredService<ObservationRedisConnection>().IsConnectionCreated.Should().BeFalse();
    }

    [Fact]
    public async Task A_multi_replica_host_composes_a_session_that_takes_part_in_the_chain()
    {
        await using var provider = BuildProvider(clustered: true);

        await using var session = await CreateAsync(provider);

        session.Should().NotBeSameAs(NoObservationSession.Instance);
        var state = SessionProtocol.CreateData(new DeviceStateMessage("dev", new Dictionary<string, object> { ["on"] = true }));
        session.Assign(state, DateTimeOffset.UtcNow).Should().Be(0, "replication is disabled by default, so nothing is observed");
        provider.GetRequiredService<ObservationRedisConnection>().IsConnectionCreated.Should().BeFalse(
            "creating a session writes nothing until it runs");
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
