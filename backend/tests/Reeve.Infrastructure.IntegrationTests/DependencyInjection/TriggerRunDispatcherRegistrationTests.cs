using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class TriggerRunDispatcherRegistrationTests
{
    [Fact]
    public void The_runner_fires_into_the_dispatcher_the_host_starts_and_stops_after_the_feed_driven_triggers()
    {
        var services = Services();
        using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<TriggerRunDispatcher>();

        var hosted = services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
        var dispatcherSlot = hosted.FindIndex(d => d.ImplementationFactory is { } factory && Resolves(factory, provider, dispatcher));
        var feedDrivenSlot = hosted.FindIndex(d => d.ImplementationType == typeof(FeedDrivenTriggerHostedService));

        dispatcherSlot.Should().BeGreaterThanOrEqualTo(0, "the instance the runner is given must be the one the host starts");
        feedDrivenSlot.Should().BeGreaterThanOrEqualTo(0);
        dispatcherSlot.Should().BeLessThan(feedDrivenSlot,
            "the host stops in reverse order, and the feed-driven triggers must stop before the runs they queue");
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

    [Theory]
    [InlineData("MaxConcurrent", "0")]
    [InlineData("QueueCapacity", "0")]
    public void A_dispatcher_that_could_never_run_anything_refuses_to_start(string option, string value)
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            [$"{TriggerRunOptions.SectionName}:{option}"] = value,
        });

        var read = () => provider.GetRequiredService<IOptions<TriggerRunOptions>>().Value;

        read.Should().Throw<OptionsValidationException>();
    }

    private static ServiceProvider BuildProvider(Dictionary<string, string?>? extra = null) =>
        Services(extra).BuildServiceProvider();

    internal static ServiceCollection InfrastructureServices() => Services();

    private static ServiceCollection Services(Dictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
        };
        foreach (var (key, value) in extra ?? [])
        {
            settings[key] = value;
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostApplicationLifetime, StubLifetime>();
        services.AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), new StubEnvironment());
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
