using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.DependencyInjection;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class WorkflowEngineWiringTests
{
    [Fact]
    public void A_deployment_that_asked_for_no_container_ceiling_gets_none()
    {
        Ceiling(configured: null).Should().BeNull(
            "the engine cannot size a container's body, so an unasked-for deadline cuts a branch between "
            + "opening a valve and closing it");
    }

    [Fact]
    public void A_deployment_that_asked_for_a_container_ceiling_gets_the_number_it_asked_for()
    {
        Ceiling(configured: "45").Should().Be(45);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("86401")]
    public void A_ceiling_outside_the_range_stops_startup_with_a_message_that_names_the_key(string configured)
    {
        var act = () => Ceiling(configured);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("Workflow:Engine:ContainerTimeoutSeconds");
    }

    [Theory]
    [InlineData("Workflow:Engine:RefusedReplayGiveUpAfterSeconds", "59")]
    [InlineData("Workflow:Engine:RefusedReplayGiveUpAfterSeconds", "86401")]
    public void An_engine_interval_outside_its_range_stops_startup_with_a_message_that_names_the_key(
        string key, string configured)
    {
        var act = () => Registered(key, configured);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(key);
    }

    [Fact]
    public void A_replica_id_past_the_column_it_is_written_to_stops_startup_naming_the_setting()
    {
        var act = () => Registered("Workflow:Engine:ReplicaId", new string('r', 201));

        act.Should().Throw<InvalidOperationException>().Which.Message
            .Should().Contain("Workflow:Engine:ReplicaId").And.Contain("201").And.Contain("200");
    }

    [Fact]
    public void A_replica_id_exactly_as_wide_as_its_column_is_taken()
    {
        Registered("Workflow:Engine:ReplicaId", new string('r', 200));
    }

    [Fact]
    public void A_deployment_that_set_a_stop_window_gives_its_hosted_services_that_long()
    {
        ShutdownTimeout(configured: "45").Should().Be(TimeSpan.FromSeconds(45),
            "a run in flight saves its state inside this, and is killed mid-save past it");
    }

    [Theory]
    [InlineData("4")]
    [InlineData("601")]
    public void A_stop_window_outside_its_range_stops_startup_with_a_message_that_names_the_key(string configured)
    {
        var act = () => ShutdownTimeout(configured);

        act.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().Contain("Hosting:ShutdownTimeoutSeconds");
    }

    [Fact]
    public void A_deployment_that_set_no_start_window_still_bounds_the_start()
    {
        var window = StartupTimeout(configured: null);

        window.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThan(TimeSpan.FromHours(1),
            "a first load that never finishes holds the process up and silent, where only an exit lets a restart policy act");
    }

    [Fact]
    public void A_deployment_that_set_a_start_window_gives_the_start_that_long()
    {
        StartupTimeout(configured: "900").Should().Be(TimeSpan.FromSeconds(900),
            "an operator whose upgrade loads slowly has to be able to raise the bound the process exits at");
    }

    [Theory]
    [InlineData("29")]
    [InlineData("3601")]
    public void A_start_window_outside_its_range_stops_startup_with_a_message_that_names_the_key(string configured)
    {
        var act = () => StartupTimeout(configured);

        act.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().Contain("Hosting:StartupTimeoutSeconds");
    }

    private static int? Ceiling(string? configured) =>
        EngineOptions("Workflow:Engine:ContainerTimeoutSeconds", configured).DefaultContainerTimeoutSeconds;

    private static ReeveWorkflow.EntityFrameworkCore.WorkflowEngineOptions EngineOptions(
        string key, string? configured) =>
        Instance<ReeveWorkflow.EntityFrameworkCore.WorkflowEngineOptions>(Registered(key, configured));

    private static TimeSpan ShutdownTimeout(string? configured)
    {
        var services = Registered("Hosting:ShutdownTimeoutSeconds", configured);
        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout;
    }

    private static TimeSpan StartupTimeout(string? configured)
    {
        var services = Registered("Hosting:StartupTimeoutSeconds", configured);
        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IOptions<HostOptions>>().Value.StartupTimeout;
    }

    private static T Instance<T>(IServiceCollection services) where T : class
    {
        var registered = services.LastOrDefault(d => d.ServiceType == typeof(T))?.ImplementationInstance as T;

        registered.Should().NotBeNull($"{typeof(T).Name} is registered as the instance it was configured with");
        return registered!;
    }

    private static IServiceCollection Registered(string key, string? configured)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["Workflow:Engine:ReplicaId"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
        };

        if (configured is not null)
        {
            settings[key] = configured;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostApplicationLifetime>(new StubLifetime());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.AddClusterServices(configuration);
        services.AddClusterLibraryStandIns();
        return services;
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
        public string ContentRootPath { get; set; } = System.IO.Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = System.IO.Directory.GetCurrentDirectory();
    }
}
