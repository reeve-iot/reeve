using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Workloads.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class ApplicationTimeProviderTests
{
    [Fact]
    public void TimeProvider_resolves_to_the_adapter_over_Reeve_s_own_clock()
    {
        using var provider = BuildProvider();

        var time = provider.GetRequiredService<TimeProvider>();

        time.Should().NotBeSameAs(TimeProvider.System);
        time.GetUtcNow().Should().BeCloseTo(
            provider.GetRequiredService<ISystemClock>().UtcNow, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void The_workloads_clock_resolves_through_it_with_no_Reeve_adapter_left()
    {
        using var provider = BuildProvider();

        var clock = provider.GetRequiredService<IWorkloadClock>();

        clock.GetType().Assembly.GetName().Name.Should().StartWith("Reeve.Workloads");
        clock.UtcNow.Should().BeCloseTo(
            provider.GetRequiredService<ISystemClock>().UtcNow, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void A_service_that_takes_a_TimeProvider_optionally_is_handed_Reeve_s()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        var store = scope.ServiceProvider.GetRequiredService<IRuntimeSettingsStore>();

        Injected(store).Should().BeSameAs(provider.GetRequiredService<TimeProvider>());
    }

    [Fact]
    public async Task The_wait_blocks_follow_the_system_clock_not_the_container_clock()
    {
        var pinned = new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var provider = BuildProvider(services => services.AddSingleton<ISystemClock>(new TestClock(pinned)));
        provider.GetRequiredService<TimeProvider>().GetUtcNow().Should().Be(pinned);
        var waitTemplate = provider.GetServices<IWorkflowBlockRegistration>()
            .OfType<BuiltInWorkflowBlocks>().Single()
            .GetWorkflowBlockFactories().Single(factory => factory.BlockTypeId == "WaitTemplate");
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = NullLogger.Instance,
            Services = provider,
        };
        var inputs = new Dictionary<string, object?> { ["TimeoutSeconds"] = 60L };

        var parked = await Assert.ThrowsAsync<WorkflowSuspendException>(
            () => waitTemplate.Create().ExecuteAsync(inputs, context, CancellationToken.None));

        parked.SuspendResult.TimeoutAtUtc.Should().BeAfter(pinned.AddDays(1));
    }

    private static TimeProvider? Injected(object service)
        => service.GetType()
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Where(field => field.FieldType == typeof(TimeProvider))
            .Select(field => (TimeProvider?)field.GetValue(service))
            .Single();

    private static ServiceProvider BuildProvider(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = LaneRedis.CompositionConnectionString,
        }).Build();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterServices(configuration);
        configure?.Invoke(services);
        return services.BuildServiceProvider();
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
