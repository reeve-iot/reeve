using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.DependencyInjection;
using ReeveWorkflow.Debug;
using ReeveWorkflow.History;
using Xunit;
using ReeveWorkflow.Core.Hosting;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class WorkflowRetentionRegistrationTests
{
    private static ServiceProvider Container(Dictionary<string, string?> settings)
        => Registrations(Configuration(settings)).BuildServiceProvider();

    private static IConfiguration Configuration(Dictionary<string, string?> settings)
    {
        return new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = LaneRedis.CompositionConnectionString,
        }.Concat(settings).ToDictionary(p => p.Key, p => p.Value)).Build();
    }

    private static ServiceCollection Registrations(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(configuration);
        services.AddSingleton<IHostApplicationLifetime>(new StubLifetime());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        var mutexes = Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>();
        mutexes.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Reeve.Infrastructure.Cluster.Mutex.IClusterMutex?>(null));
        services.AddSingleton(mutexes);
        return services;
    }

    [Fact]
    public void An_operators_retention_settings_reach_the_librarys_own_options()
    {
        using var provider = Container(new Dictionary<string, string?>
        {
            ["Workflow:ExecutionHistory:RetentionDays"] = "30",
            ["Workflow:ExecutionHistory:DeleteBatchSize"] = "250",
            ["Workflow:ExecutionHistory:MaxDeletesPerSweep"] = "900",
            ["Workflow:ExecutionHistory:SweepIntervalHours"] = "2",
            ["Workflow:ExecutionHistory:MaxSweepSeconds"] = "45",
            ["Workflow:Retention:MaxVersionsPerWorkflow"] = "7",
            ["Workflow:Retention:RetentionDays"] = "11",
        });

        var options = provider.GetRequiredService<
            Microsoft.Extensions.Options.IOptions<WorkflowRetentionOptions>>().Value;

        options.ExecutionHistory.RetentionDays.Should().Be(30);
        options.ExecutionHistory.DeleteBatchSize.Should().Be(250);
        options.ExecutionHistory.MaxDeletesPerSweep.Should().Be(900);
        options.ExecutionHistory.SweepIntervalHours.Should().Be(2);
        options.ExecutionHistory.MaxSweepSeconds.Should().Be(45);
        options.Versions.MaxVersionsPerWorkflow.Should().Be(7);
        options.Versions.RetentionDays.Should().Be(11);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("3601")]
    public void A_sweep_bound_outside_its_range_is_refused_rather_than_quietly_clamped(string configured)
    {
        var read = () =>
        {
            using var provider = Container(new Dictionary<string, string?>
            {
                ["Workflow:ExecutionHistory:MaxSweepSeconds"] = configured
            });
            return provider.GetRequiredService<
                Microsoft.Extensions.Options.IOptions<WorkflowRetentionOptions>>().Value;
        };

        read.Should().Throw<Exception>("a number outside the documented range is a misconfiguration, not a hint")
            .Which.Should().Match<Exception>(
                ex => Unwrap(ex) is ArgumentOutOfRangeException,
                "and the refusal has to name the setting rather than fail as something else");
    }

    private static Exception Unwrap(Exception exception) =>
        exception.InnerException is { } inner ? Unwrap(inner) : exception;

    [Fact]
    public void An_install_that_configures_nothing_still_gets_bounded_retention()
    {
        using var provider = Container([]);

        var options = provider.GetRequiredService<
            Microsoft.Extensions.Options.IOptions<WorkflowRetentionOptions>>().Value;

        options.ExecutionHistory.RetentionDays.Should().Be(90);
        options.Versions.MaxVersionsPerWorkflow.Should().Be(50);
        options.Versions.RetentionDays.Should().Be(365);
    }

    [Fact]
    public void The_leader_gate_is_derived_from_the_hosts_own_lock()
    {
        using var provider = Container([]);

        provider.GetRequiredService<IWorkflowLeaderGate>()
            .Should().BeOfType<ReeveWorkflow.Core.Hosting.Defaults.LockedLeaderGate>();
        provider.GetRequiredService<ReeveWorkflowClock>().Should().NotBeNull();
    }

    [Fact]
    public void All_three_sweeps_are_hosted()
    {
        var configuration = Configuration([]);

        var hosted = Registrations(configuration)
            .Where(d => d.ServiceType == typeof(IHostedService))
            .Select(d => d.ImplementationType ?? d.ImplementationFactory?.GetType().GenericTypeArguments[1])
            .ToList();

        hosted.Should().Contain(typeof(WorkflowDebugSessionRetentionService));
        hosted.Should().Contain(typeof(WorkflowExecutionHistoryRetentionService));
        hosted.Should().Contain(typeof(WorkflowVersionRetentionService));
    }

    [Fact]
    public async Task The_debug_sweep_reads_the_window_an_operator_wrote_in_Reeves_own_section()
    {
        await using var provider = Container(new Dictionary<string, string?>
        {
            ["Debug:SnapshotRetentionDays"] = "3",
        });

        provider.GetRequiredService<IOptions<WorkflowDebugOptions>>().Value
            .SnapshotRetentionDays.Should().Be(3);
    }

    [Fact]
    public void The_sweeps_and_everyone_else_read_the_same_clock()
    {
        using var provider = Container([]);

        provider.GetRequiredService<TimeProvider>().Should()
            .BeSameAs(provider.GetRequiredService<ReeveWorkflowClock>(),
                "the sweeps are handed this same instance rather than a second clock");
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
