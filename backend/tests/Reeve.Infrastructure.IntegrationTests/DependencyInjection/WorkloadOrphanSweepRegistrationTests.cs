using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins.Workloads;
using NSubstitute;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class WorkloadOrphanSweepRegistrationTests
{
    private static ServiceCollection Registered(Dictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = LaneRedis.CompositionConnectionString,
        };

        foreach (var pair in extra ?? [])
        {
            settings[pair.Key] = pair.Value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());

        services.AddSingleton<ISafeModeState>(new NotSafeMode());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddClusterServices(configuration);
        return services;
    }

    [Fact]
    public void The_sweep_is_a_unit_kind_the_library_places_and_runs()
    {
        var services = Registered();
        using var provider = services.BuildServiceProvider();

        services.Should().ContainSingle(d => d.ImplementationInstance is ReeveUnitKind
            && ((ReeveUnitKind)d.ImplementationInstance).Kind == WorkloadOrphanSweepOwnedUnit.Key
            && ((ReeveUnitKind)d.ImplementationInstance).Unit == typeof(WorkloadOrphanSweepOwnedUnit));
        provider.GetRequiredService<ReeveUnit<WorkloadOrphanSweepOwnedUnit>>().Should().BeAssignableTo<Reeve.Cluster.IOwnedUnit>();
    }

    [Fact]
    public async Task The_sweep_resolves_from_the_scope_its_unit_creates()
    {
        await using var provider = Registered().BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        scope.ServiceProvider.GetRequiredService<WorkloadOrphanSweep>().Should().NotBeNull();
    }

    [Fact]
    public void The_two_sighting_memory_survives_between_passes()
    {
        using var provider = Registered().BuildServiceProvider();
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();

        first.ServiceProvider.GetRequiredService<WorkloadOrphanSweepState>().Should()
            .BeSameAs(second.ServiceProvider.GetRequiredService<WorkloadOrphanSweepState>());
    }

    [Fact]
    public void The_operators_settings_reach_the_sweep()
    {
        using var provider = Registered(new Dictionary<string, string?>
        {
            ["Workloads:OrphanSweep:Enabled"] = "false",
            ["Workloads:OrphanSweep:Interval"] = "00:11:00",
            ["Workloads:OrphanSweep:MaxOrphansPerPass"] = "2",
        }).BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<WorkloadOrphanSweepOptions>>().Value;

        options.Enabled.Should().BeFalse();
        options.Interval.Should().Be(TimeSpan.FromMinutes(11));
        options.MaxOrphansPerPass.Should().Be(2);
    }

    [Fact]
    public void An_unconfigured_host_sweeps_on_the_documented_defaults()
    {
        using var provider = Registered().BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<WorkloadOrphanSweepOptions>>().Value;

        options.Enabled.Should().BeTrue();
        options.Interval.Should().Be(TimeSpan.FromMinutes(5));
        options.MaxOrphansPerPass.Should().Be(5);
    }

    private sealed class NotSafeMode : ISafeModeState
    {
        public bool IsActive => false;

        public string? Reason => null;

        public bool IsAutoEngaged => false;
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
