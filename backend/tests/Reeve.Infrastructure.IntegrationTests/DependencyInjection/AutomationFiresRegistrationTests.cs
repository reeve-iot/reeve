using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.DependencyInjection;
using Xunit;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class AutomationFiresRegistrationTests
{
    [Fact]
    public async Task The_host_stops_the_feeds_first_then_the_waiting_fires_and_then_the_runs()
    {
        var services = InfrastructureServices();
        services.AddSingleton(Substitute.For<IWorkflowEngine>());
        await using var provider = services.BuildServiceProvider();
        var hosted = services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
        int SlotOf(object expected) =>
            hosted.FindIndex(d => d.ImplementationFactory is { } factory && Resolves(factory, provider, expected));

        var runs = SlotOf(provider.GetRequiredService<IAutomationRunStarts>());
        var fires = SlotOf(provider.GetRequiredService<IAutomationFires>());
        var feeds = hosted.FindIndex(d => d.ImplementationType == typeof(TriggerFeedSubscriber));

        runs.Should().BeGreaterThanOrEqualTo(0, "the instance that starts runs must be the one the host waits for");
        fires.Should().BeGreaterThan(runs, "the host stops in reverse order, and a waiting fire still needs a place to start");
        feeds.Should().BeGreaterThan(fires, "a report that is matched during the stop must still find an open queue");
    }

    private static bool Resolves(Func<IServiceProvider, object> factory, IServiceProvider provider, object expected)
    {
        try
        {
            return ReferenceEquals(factory(provider), expected);
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static ServiceCollection InfrastructureServices()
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
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostApplicationLifetime, StubLifetime>();
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddClusterServices(configuration);
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        return services;
    }

    private sealed class StubLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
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
